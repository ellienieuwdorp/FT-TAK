using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Pki;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api;

/// <summary>
/// Generates a ready-to-import ATAK/iTAK connection data package (.zip): the CA
/// truststore, a freshly-issued client certificate, and a connection profile
/// pointing at this server's TLS CoT port. The client imports it and connects
/// over mTLS immediately — no on-device enrollment round-trip.
///
/// ATAK and iTAK need genuinely different packages (format confirmed against the
/// OpenTAKServer source):
///   • ATAK  — a MANIFEST-based package, files under a folder, cert keys live in
///             the <c>cot_streams</c> block with a trailing stream index (…0).
///   • iTAK  — a flat zip, no MANIFEST, cert keys live in
///             <c>com.atakmap.app_preferences</c> without the index suffix.
/// </summary>
public static class EnrollmentPackageEndpoints
{
    private const string CertPassword = "atakatak";

    public static void MapEnrollmentPackageEndpoints(this WebApplication app)
    {
        app.MapGet("/api/enrollment/package", async (
            HttpRequest request, HttpContext ctx, DevCertificateAuthority ca, FtTakOptions options,
            IAdminStore<AuthToken> tokens, IAdminStore<IssuedCertificate> certs, ISystemClock clock,
            CancellationToken ct) =>
        {
            var client = request.Query["client"].ToString().ToLowerInvariant() is "itak" ? "itak" : "atak";
            var name = Blank(request.Query["name"]) ? "FT-TAK" : request.Query["name"].ToString().Trim();

            // Host baked into the profile: an explicit ?host= wins, else the
            // configured BaseHostname, else the host the browser used to reach us.
            var host = request.Query["host"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                host = !string.IsNullOrWhiteSpace(options.BaseHostname) ? options.BaseHostname : request.Host.Host;
            }

            // The signed-in user (resolved regardless of ?cn= so the issued
            // certificate can be bound to the account that downloaded it).
            var bearer = AuthMiddleware.ExtractBearer(ctx);
            var record = bearer is null ? null : await tokens.GetAsync(bearer, ct);

            // The certificate common name: explicit ?cn=, else the signed-in user.
            var cn = request.Query["cn"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(cn))
            {
                cn = record?.Username ?? "fttak-client";
            }

            var sslPort = options.Tls.Port;

            // Materialise the two certs: CA truststore + a new client identity,
            // both PKCS#12 protected with the well-known TAK password.
            var truststore = ca.TruststorePfx(CertPassword);
            var issued = ca.IssueClientCertificate(cn, options.CertValidityDays);
            byte[] clientPfx;
            using (var loaded = X509CertificateLoader.LoadPkcs12(issued.Pfx, null, X509KeyStorageFlags.Exportable))
            {
                clientPfx = loaded.Export(X509ContentType.Pfx, CertPassword);
            }

            await certs.AddAsync(new IssuedCertificate
            {
                Id = issued.SerialNumber,
                CommonName = issued.CommonName,
                SerialNumber = issued.SerialNumber,
                IssuedAt = clock.UtcNow,
                NotAfter = issued.NotAfter,
                Username = record?.Username,
            }, ct);

            var safeCn = Sanitize(cn);
            var clientFile = $"{safeCn}.p12";

            var (zip, fileName) = client == "itak"
                ? (BuildItakPackage(name, host, sslPort, clientFile, truststore, clientPfx), $"{safeCn}_CONFIG_iTAK.zip")
                : (BuildAtakPackage(name, host, sslPort, options.Enrollment.SecureApiPort, clientFile, truststore, clientPfx), $"{safeCn}_CONFIG.zip");

            return Results.File(zip, "application/zip", fileName);
        });
    }

    // --- ATAK/WinTAK: an inner data package (preference + certs + MANIFEST) wrapped
    // in an outer data package, mirroring the OpenTAKServer generator exactly. The
    // nested "DP inside a DP" shape is what ATAK/WinTAK expect for a connection
    // config package; a flat single package is imported inconsistently.
    private static byte[] BuildAtakPackage(
        string name, string host, int sslPort, int secureApiPort, string clientFile, byte[] truststore, byte[] clientPfx)
    {
        var folder = Guid.NewGuid().ToString("N");
        var parentFolder = Guid.NewGuid().ToString("N");
        const string innerName = "config";

        var pref = $"""
            <?xml version='1.0' standalone='yes'?>
            <preferences>
              <preference version="1" name="cot_streams">
                <entry key="count" class="class java.lang.Integer">1</entry>
                <entry key="description0" class="class java.lang.String">{Xml(name)}</entry>
                <entry key="enabled0" class="class java.lang.Boolean">true</entry>
                <entry key="connectString0" class="class java.lang.String">{Xml(host)}:{sslPort}:ssl</entry>
                <entry key="caLocation0" class="class java.lang.String">cert/truststore-root.p12</entry>
                <entry key="caPassword0" class="class java.lang.String">{CertPassword}</entry>
                <entry key="clientPassword0" class="class java.lang.String">{CertPassword}</entry>
                <entry key="certificateLocation0" class="class java.lang.String">cert/{Xml(clientFile)}</entry>
              </preference>
              <preference version="1" name="com.atakmap.app_preferences">
                <entry key="displayServerConnectionWidget" class="class java.lang.Boolean">true</entry>
                <entry key="deviceProfileEnableOnConnect" class="class java.lang.Boolean">true</entry>
                <entry key="appMgmtEnableUpdateServer" class="class java.lang.Boolean">true</entry>
                <entry key="atakUpdateServerUrl" class="class java.lang.String">https://{Xml(host)}:{secureApiPort}/api/packages</entry>
                <entry key="repoStartupSync" class="class java.lang.Boolean">true</entry>
                <entry key="updateServerCaLocation" class="class java.lang.String">/storage/emulated/0/atak/cert/truststore-root.p12</entry>
                <entry key="updateServerCaPassword" class="class java.lang.String">{CertPassword}</entry>
              </preference>
            </preferences>
            """;

        // Inner DP: the preference + the two certs, listed in its own MANIFEST.
        var innerManifest = $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <MissionPackageManifest version="2">
              <Configuration>
                <Parameter name="uid" value="{Guid.NewGuid()}"/>
                <Parameter name="name" value="{Xml(name)}"/>
                <Parameter name="onReceiveDelete" value="true"/>
              </Configuration>
              <Contents>
                <Content ignore="false" zipEntry="{folder}/preference.pref"/>
                <Content ignore="false" zipEntry="{folder}/truststore-root.p12"/>
                <Content ignore="false" zipEntry="{folder}/{Xml(clientFile)}"/>
              </Contents>
            </MissionPackageManifest>
            """;

        var inner = Zip(new (string, byte[])[]
        {
            ($"{folder}/preference.pref", Encoding.UTF8.GetBytes(pref)),
            ($"{folder}/truststore-root.p12", truststore),
            ($"{folder}/{clientFile}", clientPfx),
            ("MANIFEST/manifest.xml", Encoding.UTF8.GetBytes(innerManifest)),
        });

        // Outer DP: wraps the inner package; its MANIFEST points at the inner .zip.
        var parentManifest = $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <MissionPackageManifest version="2">
              <Configuration>
                <Parameter name="uid" value="{Guid.NewGuid()}"/>
                <Parameter name="name" value="{Xml(name)}_CONFIG"/>
              </Configuration>
              <Contents>
                <Content ignore="false" zipEntry="{parentFolder}/{innerName}.zip"/>
              </Contents>
            </MissionPackageManifest>
            """;

        return Zip(new (string, byte[])[]
        {
            ($"{parentFolder}/{innerName}.zip", inner),
            ("MANIFEST/manifest.xml", Encoding.UTF8.GetBytes(parentManifest)),
        });
    }

    // --- iTAK: flat zip, no MANIFEST, cert keys in app_preferences (unsuffixed) ---
    private static byte[] BuildItakPackage(
        string name, string host, int sslPort, string clientFile, byte[] truststore, byte[] clientPfx)
    {
        var pref = $"""
            <?xml version='1.0' standalone='yes'?>
            <preferences>
              <preference version="1" name="cot_streams">
                <entry key="count" class="class java.lang.Integer">1</entry>
                <entry key="description0" class="class java.lang.String">{Xml(name)}</entry>
                <entry key="enabled0" class="class java.lang.Boolean">true</entry>
                <entry key="connectString0" class="class java.lang.String">{Xml(host)}:{sslPort}:ssl</entry>
              </preference>
              <preference version="1" name="com.atakmap.app_preferences">
                <entry key="displayServerConnectionWidget" class="class java.lang.Boolean">true</entry>
                <entry key="deviceProfileEnableOnConnect" class="class java.lang.Boolean">true</entry>
                <entry key="caLocation" class="class java.lang.String">cert/truststore-root.p12</entry>
                <entry key="caPassword" class="class java.lang.String">{CertPassword}</entry>
                <entry key="clientPassword" class="class java.lang.String">{CertPassword}</entry>
                <entry key="certificateLocation" class="class java.lang.String">cert/{Xml(clientFile)}</entry>
              </preference>
            </preferences>
            """;

        return Zip(new (string, byte[])[]
        {
            ("config.pref", Encoding.UTF8.GetBytes(pref)),
            (clientFile, clientPfx),
            ("truststore-root.p12", truststore),
        });
    }

    private static byte[] Zip(IEnumerable<(string Path, byte[] Bytes)> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                using var s = entry.Open();
                s.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }

    private static bool Blank(Microsoft.Extensions.Primitives.StringValues v) => string.IsNullOrWhiteSpace(v.ToString());

    private static string Sanitize(string value) =>
        string.IsNullOrWhiteSpace(value) ? "fttak-client" : Regex.Replace(value, "[^A-Za-z0-9._-]+", "_");

    private static string Xml(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}
