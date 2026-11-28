using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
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

    /// <summary>
    /// The analogue of OTS Token.verify_token(): accepts the QR-enrollment JWT
    /// as the HTTP Basic password on the certificate-enrollment surface. OTS
    /// order of checks — RS256 signature with the server key (exp/nbf/aud via
    /// PyJWT), sub == username, the decoded claims hash must match the stored
    /// row (so re-minting or deleting the row invalidates older tokens),
    /// disabled, then total_uses >= max — and every successful verification
    /// increments total_uses. Returns false (never throws) on any failure.
    /// </summary>
    public static async Task<bool> VerifyAsync(
        string username, string candidate, IAdminStore<OtsQrToken> tokens,
        DevCertificateAuthority ca, ISystemClock clock, CancellationToken ct)
    {
        try
        {
            var parts = candidate.Split('.');
            if (parts.Length != 3)
            {
                return false;
            }

            // PyJWT pins algorithms=["RS256"]; anything else (incl. "none") fails.
            using var headerDoc = JsonDocument.Parse(FromBase64Url(parts[0]));
            if (headerDoc.RootElement.ValueKind != JsonValueKind.Object
                || !headerDoc.RootElement.TryGetProperty("alg", out var alg)
                || alg.ValueKind != JsonValueKind.String
                || alg.GetString() != "RS256")
            {
                return false;
            }

            using var rsa = ca.ServerCertificate.GetRSAPublicKey();
            if (rsa is null || !rsa.VerifyData(
                    Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                    FromBase64UrlBytes(parts[2]),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                return false;
            }

            using var payloadDoc = JsonDocument.Parse(FromBase64Url(parts[1]));
            var claims = payloadDoc.RootElement;
            if (claims.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // jwt.decode(..., audience="OpenTAKServer") requires a matching aud,
            // and enforces exp/nbf (leeway 0) whenever the claims are present.
            if (!claims.TryGetProperty("aud", out var aud)
                || aud.ValueKind != JsonValueKind.String
                || aud.GetString() != "OpenTAKServer")
            {
                return false;
            }

            var now = clock.UtcNow.ToUnixTimeSeconds();
            if (claims.TryGetProperty("exp", out var exp) && (exp.ValueKind != JsonValueKind.Number || exp.GetInt64() < now))
            {
                return false;
            }

            if (claims.TryGetProperty("nbf", out var nbf) && (nbf.ValueKind != JsonValueKind.Number || nbf.GetInt64() > now))
            {
                return false;
            }

            if (!claims.TryGetProperty("sub", out var sub)
                || sub.ValueKind != JsonValueKind.String
                || sub.GetString() != username)
            {
                return false;
            }

            var token = await tokens.GetAsync(username, ct);
            if (token is null || token.Disabled)
            {
                return false;
            }

            // OTS matches sha256(decoded claims) against the stored token_hash;
            // with one row per user that reduces to claim-set equality with the
            // stored row (max/nbf/exp appear in the JWT only when truthy).
            if (!claims.TryGetProperty("iat", out var iat)
                || iat.ValueKind != JsonValueKind.Number || iat.GetInt64() != token.Iat
                || !ClaimMatches(claims, "max", token.MaxUses is int m && m != 0 ? m : null)
                || !ClaimMatches(claims, "nbf", token.Nbf is long n && n != 0 ? n : null)
                || !ClaimMatches(claims, "exp", token.Exp is long e && e != 0 ? e : null))
            {
                return false;
            }

            if (claims.TryGetProperty("max", out var max) && token.TotalUses >= max.GetInt64())
            {
                return false;
            }

            token.TotalUses += 1;
            await tokens.UpdateAsync(token, ct);
            return true;
        }
        catch
        {
            // OTS wraps verify_token in a blanket except → False.
            return false;
        }
    }

    /// <summary>Optional claim ⟷ stored value: present iff stored, and equal.</summary>
    private static bool ClaimMatches(JsonElement claims, string name, long? stored)
    {
        var present = claims.TryGetProperty(name, out var value);
        return stored is long expected
            ? present && value.ValueKind == JsonValueKind.Number && value.GetInt64() == expected
            : !present;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64UrlBytes(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    private static string FromBase64Url(string value) =>
        Encoding.UTF8.GetString(FromBase64UrlBytes(value));
}
