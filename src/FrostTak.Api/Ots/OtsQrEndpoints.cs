using System.Globalization;
using System.Text.Json;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS QR/trust surface: /api/atak_qr_string (POST/GET/DELETE),
/// /api/itak_qr_string, and the public /api/truststore download. The QR
/// endpoints gate themselves on the middleware-stashed token (Flask-Security
/// 401 envelope when absent); bodies are exact-key dictionaries. OTS's
/// Python-side quirks (truthiness gates, int() error strings, ms→s division,
/// disabled NULLed when absent) are reproduced because the portal sees them
/// verbatim.
/// </summary>
public static class OtsQrEndpoints
{
    public static void MapOtsQrEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // POST /api/atak_qr_string — upsert the caller's (or, for an admin,
        // any user's) enrollment-token row and return claims + tak:// string.
        api.MapPost("/atak_qr_string", async (
            HttpContext ctx, FtTakOptions options, DevCertificateAuthority ca,
            IAdminStore<OtsQrToken> tokens, IAdminStore<User> users, ISystemClock clock,
            CancellationToken ct) =>
        {
            var auth = OtsAuth.Token(ctx);
            if (auth is null)
            {
                return OtsJson.Unauthenticated();
            }

            // OTS wraps the whole handler in `except BaseException` → 400
            // {"success": false, "error": str(e)}; the content-type and
            // JSON-shape failures below surface werkzeug's message strings.
            try
            {
                if (!ctx.Request.HasJsonContentType())
                {
                    return OtsJson.SuccessError(
                        400,
                        "415 Unsupported Media Type: Did not attempt to load JSON data because the request Content-Type was not 'application/json'.");
                }

                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
                var body = doc.RootElement;
                if (body.ValueKind != JsonValueKind.Object)
                {
                    // request.json.get(...) on a non-dict body → AttributeError.
                    return OtsJson.SuccessError(400, $"'{PyTypeName(body)}' object has no attribute 'get'");
                }

                // Falsy username (absent, null, "") falls back to the caller.
                var username = auth.Username;
                if (body.TryGetProperty("username", out var userEl) && Truthy(userEl))
                {
                    username = userEl.ValueKind == JsonValueKind.String ? userEl.GetString()! : userEl.GetRawText();
                }

                if (username != auth.Username)
                {
                    if (!OtsAuth.IsAdmin(auth))
                    {
                        return OtsJson.SuccessError(401, "Cannot generate QR for another user");
                    }

                    if ((await users.ListAsync(ct)).All(u => u.Username != username))
                    {
                        return OtsJson.SuccessError(404, $"No such user: {username}");
                    }
                }

                var token = await tokens.GetAsync(username, ct);
                var isNew = token is null;
                token ??= new OtsQrToken
                {
                    Id = username,
                    Username = username,
                    Iat = clock.UtcNow.ToUnixTimeSeconds(),
                };

                // Absent-or-falsy exp/nbf leave the stored values untouched
                // (contract audit correction 3: no clearing on omission).
                if (body.TryGetProperty("exp", out var expEl) && Truthy(expEl))
                {
                    token.Exp = EpochSeconds(PyInt(expEl));
                }

                if (body.TryGetProperty("nbf", out var nbfEl) && Truthy(nbfEl))
                {
                    token.Nbf = EpochSeconds(PyInt(nbfEl));
                }

                // max: a ValueError is swallowed (stored max untouched) and
                // only a positive int assigns; a TypeError still becomes a 400.
                if (body.TryGetProperty("max", out var maxEl) && Truthy(maxEl))
                {
                    try
                    {
                        var maxUses = PyInt(maxEl);
                        if (maxUses > 0)
                        {
                            token.MaxUses = (int)Math.Min(maxUses, int.MaxValue);
                        }
                    }
                    catch (PyValueError)
                    {
                        // OTS ignores int("abc") on max.
                    }
                }

                // "disabled" is the one field forcibly reset when absent — OTS
                // NULLs it, re-enabling a previously disabled token.
                object? disabledEcho = null;
                if (body.TryGetProperty("disabled", out var disabledEl))
                {
                    token.Disabled = Truthy(disabledEl);
                    disabledEcho = disabledEl.Clone(); // POST echoes the raw value back
                }
                else
                {
                    token.Disabled = false;
                }

                token.Username = username;
                if (isNew)
                {
                    await tokens.AddAsync(token, ct);
                }
                else
                {
                    await tokens.UpdateAsync(token, ct); // total_uses is NOT reset
                }

                var response = OtsShapes.QrTokenJson(token);
                response["success"] = true;
                response["disabled"] = disabledEcho;
                response["qr_string"] = QrString(ctx, options, username, OtsJwt.Generate(token, ca));
                return Results.Json(response);
            }
            catch (JsonException)
            {
                // Flask's request.json on malformed JSON raises BadRequest,
                // str()'d into the blanket 400 body.
                return OtsJson.SuccessError(
                    400, "400 Bad Request: The browser (or proxy) sent a request that the server could not understand.");
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(400, e.Message);
            }
        });

        // GET /api/atak_qr_string — regenerate the QR string from the stored
        // claims. ?username= is honoured only for administrators. No blanket
        // try in OTS either: unexpected failures surface as a plain 500.
        api.MapGet("/atak_qr_string", async (
            HttpContext ctx, FtTakOptions options, DevCertificateAuthority ca,
            IAdminStore<OtsQrToken> tokens, CancellationToken ct) =>
        {
            var auth = OtsAuth.Token(ctx);
            if (auth is null)
            {
                return OtsJson.Unauthenticated();
            }

            var username = TargetUsername(ctx, auth);
            var token = await tokens.GetAsync(username, ct);
            if (token is null)
            {
                return OtsJson.SuccessError(404, $"No token found for {username}");
            }

            var response = OtsShapes.QrTokenJson(token);
            response["success"] = true;
            response["disabled"] = token.Disabled ? (object?)true : null;
            response["total_uses"] = token.TotalUses;
            response["qr_string"] = QrString(ctx, options, token.Username, OtsJwt.Generate(token, ca));
            return Results.Json(response);
        });

        // DELETE /api/atak_qr_string — idempotent: 200 even when no row existed.
        api.MapDelete("/atak_qr_string", async (
            HttpContext ctx, IAdminStore<OtsQrToken> tokens, CancellationToken ct) =>
        {
            var auth = OtsAuth.Token(ctx);
            if (auth is null)
            {
                return OtsJson.Unauthenticated();
            }

            try
            {
                await tokens.DeleteAsync(TargetUsername(ctx, auth), ct);
                return OtsJson.SuccessTrue();
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(500, $"Failed to delete token: {e.Message}");
            }
        });

        // GET /api/itak_qr_string — Flask returns a bare str, so the body goes
        // out as text/html (not JSON, not text/plain).
        api.MapGet("/itak_qr_string", (HttpContext ctx, FtTakOptions options) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            var host = Host(ctx, options);
            return Results.Content(
                $"OpenTAKServer_{host},{host},{options.Tls.Port},SSL", "text/html; charset=utf-8");
        });

        // GET /api/truststore — public (middleware allowlist): the CA cert as
        // a PKCS#12 with the well-known TAK passphrase, named for the host.
        api.MapGet("/truststore", (HttpContext ctx, DevCertificateAuthority ca, FtTakOptions options) =>
            Results.File(
                ca.TruststorePfx(),
                "application/x-pkcs12",
                $"truststore_root_{Host(ctx, options)}.p12"));
    }

    /// <summary>?username= is honoured only for administrators, and only when non-empty.</summary>
    private static string TargetUsername(HttpContext ctx, AuthToken auth)
    {
        var requested = ctx.Request.Query["username"].ToString();
        return OtsAuth.IsAdmin(auth) && requested.Length != 0 ? requested : auth.Username;
    }

    // Host baked into generated strings: the configured public hostname wins,
    // else the host the request arrived on (OTS always uses the Host header).
    private static string Host(HttpContext ctx, FtTakOptions options) =>
        string.IsNullOrWhiteSpace(options.BaseHostname) ? ctx.Request.Host.Host : options.BaseHostname;

    // OTS composes the tak:// URL with a raw f-string — no URL encoding, and
    // the host= query value itself carries ":<port>".
    private static string QrString(HttpContext ctx, FtTakOptions options, string username, string jwt) =>
        $"tak://com.atakmap.app/enroll?host={Host(ctx, options)}:{options.Tls.Port}&username={username}&token={jwt}";

    // OTS treats epoch values above 2^31-1 as milliseconds and divides by 1000
    // (true division — OTS keeps the fraction as a float; the long-typed
    // domain column truncates it).
    private static long EpochSeconds(long value) => value > 2147483647 ? (long)(value / 1000.0) : value;

    /// <summary>Python truthiness over a JSON value.</summary>
    private static bool Truthy(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => v.GetDouble() != 0,
        JsonValueKind.String => v.GetString()!.Length != 0,
        JsonValueKind.Array => v.GetArrayLength() != 0,
        JsonValueKind.Object => v.EnumerateObject().Any(),
        _ => false,
    };

    // Python int(): numbers truncate toward zero; strings must parse as
    // base-10 integers (ValueError otherwise); anything else is a TypeError.
    // The error strings mirror CPython's because OTS returns str(e) verbatim
    // in the 400 body.
    private static long PyInt(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Number:
                return v.TryGetInt64(out var whole) ? whole : (long)v.GetDouble();
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.String:
                var s = v.GetString()!;
                return long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : throw new PyValueError($"invalid literal for int() with base 10: '{s}'");
            default:
                throw new PyTypeError(
                    $"int() argument must be a string, a bytes-like object or a real number, not '{PyTypeName(v)}'");
        }
    }

    private static string PyTypeName(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Array => "list",
        JsonValueKind.Object => "dict",
        JsonValueKind.String => "str",
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.Number => v.TryGetInt64(out _) ? "int" : "float",
        _ => "NoneType",
    };

    /// <summary>Python ValueError analogue — swallowed for "max", a 400 otherwise.</summary>
    private sealed class PyValueError(string message) : Exception(message);

    /// <summary>Python TypeError analogue — always a 400.</summary>
    private sealed class PyTypeError(string message) : Exception(message);
}
