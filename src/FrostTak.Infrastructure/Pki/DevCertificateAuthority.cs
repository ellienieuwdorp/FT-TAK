using System.Formats.Asn1;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace FrostTak.Infrastructure.Pki;

/// <summary>
/// Development PKI: mints a CA + server certificate (persisted under
/// <c>{DataDir}/pki</c>) and issues client certificates for TAK enrollment.
/// The subject DN is configurable via <see cref="CaSettings"/> (org, country,
/// locality…) so the setup wizard can brand the authority. Seed of the full
/// certificate-enrollment context.
/// </summary>
public sealed class DevCertificateAuthority(string dataDir)
{
    private readonly string _dir = Path.Combine(dataDir, "pki");

    public X509Certificate2 CaCertificate { get; private set; } = null!;

    public X509Certificate2 ServerCertificate { get; private set; } = null!;

    /// <summary>
    /// The issuing chain (CA public cert) to serve alongside the leaf. TLS
    /// clients that validate strictly (ATAK's trust-store check) want the full
    /// chain on the wire, not just the leaf.
    /// </summary>
    public X509Certificate2Collection ServerChain =>
        CaCertificate is null
            ? []
            : [X509CertificateLoader.LoadCertificate(CaCertificate.RawData)];

    /// <summary>Leaf + chain context for raw SslStream listeners (the mTLS CoT port).</summary>
    public System.Net.Security.SslStreamCertificateContext ServerCertificateContext =>
        System.Net.Security.SslStreamCertificateContext.Create(ServerCertificate!, ServerChain, offline: true);

    private string CaPath => Path.Combine(_dir, "ca.pfx");

    private string ServerPath => Path.Combine(_dir, "server.pfx");

    /// <summary>Load the CA if present, else generate one with default settings.</summary>
    public void EnsureCreated()
    {
        Directory.CreateDirectory(_dir);
        if (File.Exists(CaPath) && File.Exists(ServerPath))
        {
            CaCertificate = Load(CaPath);
            ServerCertificate = Load(ServerPath);
            return;
        }

        GenerateCa(CaSettings.Default);
    }

    /// <summary>
    /// (Re)generate the CA + server certificate from <paramref name="settings"/>,
    /// overwriting any existing material. New TLS handshakes pick up the new
    /// server certificate immediately (the listener reads it per-connection).
    /// </summary>
    public CaInfo GenerateCa(CaSettings settings, IEnumerable<string>? extraHosts = null)
    {
        Directory.CreateDirectory(_dir);
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);

        var caSubject = BuildSubject(
            string.IsNullOrWhiteSpace(settings.CommonName) ? "FT-TAK CA" : settings.CommonName, settings);
        using var caKey = RSA.Create(4096);
        var caReq = new CertificateRequest(caSubject, caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        using var ca = caReq.CreateSelfSigned(notBefore, DateTimeOffset.UtcNow.AddYears(10));

        using var serverWithKey = CreateServerCertificate(ca, settings, extraHosts, notBefore);

        File.WriteAllBytes(CaPath, ca.Export(X509ContentType.Pfx));
        File.WriteAllBytes(ServerPath, serverWithKey.Export(X509ContentType.Pfx));
        File.WriteAllText(Path.Combine(_dir, "ca.pem"), ca.ExportCertificatePem());

        CaCertificate = Load(CaPath);
        ServerCertificate = Load(ServerPath);
        return Info();
    }

    /// <summary>
    /// Re-mint ONLY the server certificate from the existing CA, refreshing its
    /// Subject Alternative Names. The CA — and therefore every already-enrolled
    /// client identity — is left untouched, so devices stay enrolled. Strict
    /// clients (iTAK validates the address it dialed against the SAN; ATAK does
    /// not) need the server's hostname/IP present here, or the TLS handshake is
    /// rejected before the app ever sees the connection. New handshakes use the
    /// refreshed cert immediately.
    /// </summary>
    public CaInfo RegenerateServerCertificate(CaSettings settings, IEnumerable<string>? extraHosts = null)
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        using var serverWithKey = CreateServerCertificate(
            CaCertificate!, settings, extraHosts, DateTimeOffset.UtcNow.AddDays(-1));
        File.WriteAllBytes(ServerPath, serverWithKey.Export(X509ContentType.Pfx));
        ServerCertificate = Load(ServerPath);
        return Info();
    }

    /// <summary>
    /// Ensure the live server certificate's SAN already covers every host in
    /// <paramref name="hosts"/> (e.g. the configured public hostname/IP),
    /// re-minting the server cert from the existing CA when one is missing.
    /// Idempotent and cheap — a no-op once the SAN lists them. Returns true when
    /// a regeneration happened.
    /// </summary>
    public bool EnsureServerCertCovers(CaSettings settings, IEnumerable<string> hosts)
    {
        var wanted = hosts
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .ToList();
        if (wanted.Count == 0)
        {
            return false;
        }

        var covered = CurrentServerSanEntries();
        if (wanted.All(covered.Contains))
        {
            return false;
        }

        RegenerateServerCertificate(settings, wanted);
        return true;
    }

    private HashSet<string> CurrentServerSanEntries()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var raw = ServerCertificate?.Extensions["2.5.29.17"];
        if (raw is not null)
        {
            var san = new X509SubjectAlternativeNameExtension(raw.RawData, raw.Critical);
            foreach (var dns in san.EnumerateDnsNames())
            {
                set.Add(dns);
            }

            foreach (var ip in san.EnumerateIPAddresses())
            {
                set.Add(ip.ToString());
            }
        }

        return set;
    }

    private X509Certificate2 CreateServerCertificate(
        X509Certificate2 issuer, CaSettings settings, IEnumerable<string>? extraHosts, DateTimeOffset notBefore)
    {
        using var serverKey = RSA.Create(2048);
        var serverReq = new CertificateRequest(
            BuildSubject("FT-TAK Server", settings), serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        serverReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        serverReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));

        // iTAK rejects the handshake unless the address it dialed is in the SAN,
        // so every reachable name/IP must land here. An IP has to be added as an
        // IPAddress entry — a DNS entry holding an IP string does not match.
        var san = new SubjectAlternativeNameBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? host)
        {
            if (string.IsNullOrWhiteSpace(host)) return;
            host = host.Trim();
            if (!seen.Add(host)) return;
            if (IPAddress.TryParse(host, out var ip))
            {
                san.AddIpAddress(ip);
            }
            else
            {
                san.AddDnsName(host);
            }
        }

        Add("localhost");
        Add("127.0.0.1");
        Add(settings.Hostname);
        foreach (var host in extraHosts ?? [])
        {
            Add(host);
        }

        foreach (var ip in LocalIPv4Addresses())
        {
            Add(ip);
        }

        serverReq.CertificateExtensions.Add(san.Build());
        serverReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(serverReq.PublicKey, false));

        var serial = Guid.NewGuid().ToByteArray();
        using var serverPublic = serverReq.Create(issuer, notBefore, DateTimeOffset.UtcNow.AddYears(5), serial);
        return serverPublic.CopyWithPrivateKey(serverKey);
    }

    // The host's own non-loopback IPv4 addresses. Inside Docker these are the
    // container's bridge IPs rather than the host LAN IP, so the externally
    // reachable address is still supplied explicitly via BaseHostname; these are
    // a best-effort extra for bare-metal / host-network runs.
    private static IEnumerable<string> LocalIPv4Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Select(addr => addr.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Issue a client certificate signed by the CA (TAK client mTLS identity).</summary>
    public ClientCertificate IssueClientCertificate(string commonName, int validityDays = 730)
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        using var key = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={commonName}, O=Frost Technologies", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

        var serial = Guid.NewGuid().ToByteArray();
        var notAfter = DateTimeOffset.UtcNow.AddDays(ClampValidity(validityDays));
        using var cert = req.Create(CaCertificate!, DateTimeOffset.UtcNow.AddDays(-1), notAfter, serial);
        using var withKey = cert.CopyWithPrivateKey(key);

        var pfx = withKey.Export(X509ContentType.Pfx);
        var serialHex = cert.SerialNumber; // the X.509 serial as the handshake reports it
        var clientsDir = Path.Combine(_dir, "clients");
        Directory.CreateDirectory(clientsDir);
        File.WriteAllBytes(Path.Combine(clientsDir, $"{serialHex}.pfx"), pfx);

        return new ClientCertificate(commonName, serialHex, notAfter, pfx, cert.ExportCertificatePem());
    }

    /// <summary>
    /// Sign a PKCS#10 CSR (from a TAK client enrolling over :8446) with the CA,
    /// producing a clientAuth certificate. Returns the common name and the
    /// signed cert PEM.
    /// </summary>
    public (string CommonName, string SerialNumber, DateTimeOffset NotAfter, string Pem) SignCsr(string csrPem, int validityDays = 730)
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        var req = CertificateRequest.LoadSigningRequestPem(
            csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default, RSASignaturePadding.Pkcs1);

        var cn = req.SubjectName.EnumerateRelativeDistinguishedNames()
                     .FirstOrDefault(r => r.GetSingleElementType().FriendlyName == "CN")
                     ?.GetSingleElementValue() ?? req.SubjectName.Name;

        // CSR extensions are not loaded by default; add the ones a client needs.
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false)); // clientAuth
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

        var serial = Guid.NewGuid().ToByteArray();
        var notAfter = DateTimeOffset.UtcNow.AddDays(ClampValidity(validityDays));
        using var cert = req.Create(CaCertificate!, DateTimeOffset.UtcNow.AddDays(-1), notAfter, serial);
        return (cn, cert.SerialNumber, notAfter, cert.ExportCertificatePem());
    }

    // Keep issued-cert validity within a sane window (1 day … ~20 years); fall
    // back to the two-year default for nonsensical input.
    private static int ClampValidity(int days) => days switch
    {
        < 1 => 730,
        > 7300 => 7300,
        _ => days,
    };

    private string CrlPath => Path.Combine(_dir, "ca.crl");

    /// <summary>
    /// Build and CA-sign an X.509 CRL from the given revoked serials (the hex
    /// strings stored on <see cref="IssuedCertificate"/>), persist it to
    /// <c>pki/ca.crl</c>, and return it as PEM. A monotonic CRL number is derived
    /// from the issue time.
    /// </summary>
    public string BuildCrl(IEnumerable<(string SerialHex, DateTimeOffset RevokedAt)> revoked, DateTimeOffset now)
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        var builder = new CertificateRevocationListBuilder();
        foreach (var (serialHex, revokedAt) in revoked)
        {
            try
            {
                builder.AddEntry(Convert.FromHexString(serialHex), revokedAt, X509RevocationReason.Unspecified);
            }
            catch (FormatException)
            {
                // skip a malformed serial rather than fail the whole CRL
            }
        }

        var crlNumber = new BigInteger(now.ToUnixTimeSeconds());
        var der = builder.Build(
            CaCertificate!, crlNumber, now.AddDays(7), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var pem = PemEncoding.WriteString("X509 CRL", der);
        File.WriteAllText(CrlPath, pem);
        return pem;
    }

    /// <summary>The persisted CRL as PEM, or null if none has been generated.</summary>
    public string? CrlPemOrNull() => File.Exists(CrlPath) ? File.ReadAllText(CrlPath) : null;

    /// <summary>CA certificate as PEM (for the enrollment response + truststore).</summary>
    public string CaPem()
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        return CaCertificate!.ExportCertificatePem();
    }

    /// <summary>
    /// CA as a password-protected PKCS#12 truststore (ATAK import). Two things
    /// that TAK clients require, matched against a working OpenTAKServer package:
    /// (1) certificate ONLY — no CA private key (OTS uses <c>-nokeys</c>; a key
    /// makes ATAK reject the store); (2) the CA cert MUST carry a PKCS#9
    /// friendlyName alias (OTS uses <c>-caname</c>). A truststore with no alias
    /// registers no trust anchor, which is exactly the "Unable to validate
    /// Truststore" error. .NET's plain <c>Export</c> sets no friendlyName (and
    /// <c>X509Certificate2.FriendlyName</c> is a no-op on Linux), so the store is
    /// assembled with <see cref="Pkcs12Builder"/> and 3DES/SHA1 (Java-readable).
    /// </summary>
    public byte[] TruststorePfx(string password = "atakatak")
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        using var certOnly = X509CertificateLoader.LoadCertificate(CaCertificate!.RawData);
        var alias = CaCertificate.GetNameInfo(X509NameType.SimpleName, false);
        if (string.IsNullOrWhiteSpace(alias))
        {
            alias = "ca";
        }

        var contents = new Pkcs12SafeContents();
        var bag = contents.AddCertificate(certOnly);
        bag.Attributes.Add(FriendlyName(alias));

        var builder = new Pkcs12Builder();
        var pbe = new PbeParameters(PbeEncryptionAlgorithm.TripleDes3KeyPkcs12, HashAlgorithmName.SHA1, 2048);
        builder.AddSafeContentsEncrypted(contents, password, pbe);
        builder.SealWithMac(password, HashAlgorithmName.SHA1, 2048);
        return builder.Encode();
    }

    // PKCS#9 friendlyName attribute (OID 1.2.840.113549.1.9.20): a BMPString the
    // Java/BouncyCastle keystore loader uses as the trust-anchor alias.
    private static CryptographicAttributeObject FriendlyName(string name)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        writer.WriteCharacterString(UniversalTagNumber.BMPString, name);
        var oid = new Oid("1.2.840.113549.1.9.20", "friendlyName");
        return new CryptographicAttributeObject(oid, [new AsnEncodedData(oid, writer.Encode())]);
    }

    public CaInfo Info()
    {
        if (CaCertificate is null)
        {
            EnsureCreated();
        }

        return new CaInfo(CaCertificate!.Subject, CaCertificate.NotBefore, CaCertificate.NotAfter);
    }

    private static string BuildSubject(string commonName, CaSettings s)
    {
        var parts = new List<string> { $"CN={commonName}" };
        if (!string.IsNullOrWhiteSpace(s.Organization)) parts.Add($"O={s.Organization}");
        if (!string.IsNullOrWhiteSpace(s.OrganizationalUnit)) parts.Add($"OU={s.OrganizationalUnit}");
        if (!string.IsNullOrWhiteSpace(s.Locality)) parts.Add($"L={s.Locality}");
        if (!string.IsNullOrWhiteSpace(s.State)) parts.Add($"S={s.State}");
        if (!string.IsNullOrWhiteSpace(s.Country)) parts.Add($"C={s.Country}");
        return string.Join(", ", parts);
    }

    private static X509Certificate2 Load(string path) =>
        X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable);
}

/// <summary>Configurable CA subject fields (set by the setup wizard).</summary>
public sealed record CaSettings(
    string? CommonName = null,
    string? Organization = "Frost Technologies",
    string? OrganizationalUnit = null,
    string? Locality = null,
    string? State = null,
    string? Country = null,
    string? Hostname = null)
{
    public static CaSettings Default { get; } = new("FT-TAK CA", "Frost Technologies");
}

public sealed record ClientCertificate(string CommonName, string SerialNumber, DateTimeOffset NotAfter, byte[] Pfx, string Pem);

public sealed record CaInfo(string Subject, DateTimeOffset NotBefore, DateTimeOffset NotAfter);
