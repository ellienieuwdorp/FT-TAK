using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FrostTak.Domain.Identity;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api.Ots;

/// <summary>
/// Compact RS256 JWT for the ATAK QR-enrollment string — the analogue of OTS
/// Token.generate_token(), which signs with the OTS server key
/// (opentakserver.nopass.key). Here the signer is the FT-TAK server
/// certificate's RSA key, the same PKI role. Claims are sub/iat/iss/aud always
/// plus max/nbf/exp only when truthy, in that order (the portal treats the
/// token as opaque, but the certificate-enrollment verifier re-reads it).
/// </summary>
public static class OtsJwt
{
    // PyJWT's exact header: alg before typ.
    private const string HeaderJson = """{"alg":"RS256","typ":"JWT"}""";

    public static string Generate(OtsQrToken token, DevCertificateAuthority ca)
    {
        var claims = new Dictionary<string, object?>
        {
            ["sub"] = token.Username,
            ["iat"] = token.Iat,
            ["iss"] = "OpenTAKServer",
            ["aud"] = "OpenTAKServer",
        };

        if (token.MaxUses is int max && max != 0)
        {
            claims["max"] = max;
        }

        if (token.Nbf is long nbf && nbf != 0)
        {
            claims["nbf"] = nbf;
        }

        if (token.Exp is long exp && exp != 0)
        {
            claims["exp"] = exp;
        }

        var header = Base64Url(Encoding.UTF8.GetBytes(HeaderJson));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signingInput = Encoding.ASCII.GetBytes(header + "." + payload);

        using var rsa = ca.ServerCertificate.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("server certificate has no RSA private key");
        var signature = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
