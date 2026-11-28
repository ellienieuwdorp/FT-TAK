using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using FrostTak.Application.Options;

namespace FrostTak.Api.Security;

/// <summary>
/// The optional publicly trusted server certificate (Let's Encrypt etc.)
/// configured via <see cref="PublicCertOptions"/>. Empty when not configured
/// or the PEM files fail to load — callers fall back to the dev CA cert.
/// </summary>
public sealed class PublicServerCertificate
{
    public X509Certificate2? Certificate { get; private init; }

    public X509Certificate2Collection? Chain { get; private init; }

    public SslStreamCertificateContext? StreamContext => Certificate is null
        ? null
        : SslStreamCertificateContext.Create(Certificate, Chain, offline: true);

    public static PublicServerCertificate Load(PublicCertOptions options, Action<string> logError)
    {
        if (string.IsNullOrWhiteSpace(options.CertPemFile) || string.IsNullOrWhiteSpace(options.KeyPemFile))
        {
            return new PublicServerCertificate();
        }

        try
        {
            using var pem = X509Certificate2.CreateFromPemFile(options.CertPemFile, options.KeyPemFile);
            // Re-export: PEM-loaded ephemeral keys break the TLS stacks on
            // macOS/Windows; a PKCS#12 round-trip persists the key properly.
            var certificate = new X509Certificate2(pem.Export(X509ContentType.Pkcs12));

            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(options.CertPemFile);

            return new PublicServerCertificate { Certificate = certificate, Chain = chain };
        }
        catch (Exception ex)
        {
            logError($"Failed to load public certificate from {options.CertPemFile}: {ex.Message} — serving the dev CA cert instead");
            return new PublicServerCertificate();
        }
    }
}
