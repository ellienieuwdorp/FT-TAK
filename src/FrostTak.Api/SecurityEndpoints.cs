using FrostTak.Api.Security;
using FrostTak.Api.Transports;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Pki;
using FrostTak.Infrastructure.Identity;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api;

/// <summary>
/// Users, certificate management and the first-run setup wizard. Certificates
/// are issued by the dev <see cref="DevCertificateAuthority"/> and tracked as
/// <see cref="IssuedCertificate"/> records; the wizard is considered complete
/// once an administrator user exists.
/// </summary>
public static class SecurityEndpoints
{
    public static void MapSecurityEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // --- users --- (GET /api/users is the OTS-compat route, OtsUserEndpoints)
        api.MapPost("/users", async (HttpContext ctx, CreateUserRequest req, IAdminStore<User> store, ISystemClock clock, CancellationToken ct) =>
        {
            // This route shares the OTS pass-through path "/api/users" (so the
            // portal's GET works), which means the central admin-write gate never
            // sees it — enforce admin here, or anyone could mint an administrator.
            if (!AuthMiddleware.IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator role required" }, statusCode: 403);
            }

            if (string.IsNullOrWhiteSpace(req.Username))
            {
                return Results.BadRequest(new { error = "username is required" });
            }

            var user = new User
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Username = req.Username.Trim(),
                DisplayName = req.DisplayName,
                Role = NormalizeRole(req.Role),
                Enabled = req.Enabled ?? true,
                CreatedAt = clock.UtcNow,
                PasswordHash = string.IsNullOrEmpty(req.Password) ? null : PasswordHasher.Hash(req.Password),
            };
            await store.AddAsync(user, ct);
            return Results.Created($"/api/users/{user.Id}", user);
        });
        api.MapPost("/users/{id}/toggle", async (string id, IAdminStore<User> store, CancellationToken ct) =>
        {
            if (await store.GetAsync(id, ct) is not { } user)
            {
                return Results.NotFound();
            }

            user.Enabled = !user.Enabled;
            await store.UpdateAsync(user, ct);
            return Results.Ok(user);
        });
        api.MapDelete("/users/{id}", async (string id, IAdminStore<User> store, CancellationToken ct) =>
            await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());
        api.MapPost("/users/{id}/password", async (string id, SetPasswordRequest req, IAdminStore<User> store, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(req.Password))
            {
                return Results.BadRequest(new { error = "password is required" });
            }

            if (await store.GetAsync(id, ct) is not { } user)
            {
                return Results.NotFound();
            }

            user.PasswordHash = PasswordHasher.Hash(req.Password);
            await store.UpdateAsync(user, ct);
            return Results.NoContent();
        });

        // --- certificates ---
        // CA truststore (.p12, password 'atakatak') to import into a TAK client's
        // "Server Truststore" field so it trusts this server during enrollment.
        api.MapGet("/certs/truststore", (DevCertificateAuthority ca) =>
            Results.File(ca.TruststorePfx(), "application/x-pkcs12", "fttak-truststore.p12"));

        api.MapGet("/certs", async (DevCertificateAuthority ca, IAdminStore<IssuedCertificate> certs, CancellationToken ct) =>
        {
            var info = ca.Info();
            return Results.Ok(new
            {
                ca = new { subject = info.Subject, notBefore = info.NotBefore, notAfter = info.NotAfter },
                issued = await certs.ListAsync(ct),
            });
        });
        api.MapPost("/certs", async (IssueCertRequest req, DevCertificateAuthority ca, FrostTak.Application.Options.FtTakOptions options, IAdminStore<IssuedCertificate> certs, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.CommonName))
            {
                return Results.BadRequest(new { error = "commonName is required" });
            }

            var issued = ca.IssueClientCertificate(req.CommonName.Trim(), options.CertValidityDays);
            await certs.AddAsync(new IssuedCertificate
            {
                Id = issued.SerialNumber,
                CommonName = issued.CommonName,
                SerialNumber = issued.SerialNumber,
                IssuedAt = clock.UtcNow,
                NotAfter = issued.NotAfter,
                Username = string.IsNullOrWhiteSpace(req.Username) ? null : req.Username.Trim(),
            }, ct);

            return Results.Ok(new
            {
                commonName = issued.CommonName,
                serialNumber = issued.SerialNumber,
                notAfter = issued.NotAfter,
                pem = issued.Pem,
                pfxBase64 = Convert.ToBase64String(issued.Pfx),
            });
        });

        // Revoke a certificate (by serial or by Id): mark it revoked, refresh the
        // in-memory revoked set so the next handshake rejects it, rebuild the CRL,
        // and force-close any live session presenting that cert.
        api.MapPost("/certs/{serial}/revoke", async (
            string serial, DevCertificateAuthority ca, IAdminStore<IssuedCertificate> certs,
            ICertificateRevocationService revocation, IConnectionRegistry registry, ISystemClock clock,
            CancellationToken ct) =>
        {
            var all = (await certs.ListAsync(ct)).ToList();
            var cert = all.FirstOrDefault(c =>
                ConnectionRegistry.Normalize(c.SerialNumber) == ConnectionRegistry.Normalize(serial) || c.Id == serial);
            if (cert is null)
            {
                return Results.NotFound(new { error = $"certificate {serial} not found" });
            }

            cert.Revoked = true;
            cert.RevokedAt = clock.UtcNow;
            await certs.UpdateAsync(cert, ct);
            await revocation.RefreshAsync(ct);
            RebuildCrl(ca, all, clock);
            var dropped = registry.DisconnectBySerial(cert.SerialNumber);

            return Results.Ok(new
            {
                revoked = true,
                serialNumber = cert.SerialNumber,
                commonName = cert.CommonName,
                connectionsDropped = dropped,
            });
        });

        api.MapPost("/certs/{serial}/unrevoke", async (
            string serial, DevCertificateAuthority ca, IAdminStore<IssuedCertificate> certs,
            ICertificateRevocationService revocation, ISystemClock clock, CancellationToken ct) =>
        {
            var all = (await certs.ListAsync(ct)).ToList();
            var cert = all.FirstOrDefault(c =>
                ConnectionRegistry.Normalize(c.SerialNumber) == ConnectionRegistry.Normalize(serial) || c.Id == serial);
            if (cert is null)
            {
                return Results.NotFound(new { error = $"certificate {serial} not found" });
            }

            cert.Revoked = false;
            cert.RevokedAt = null;
            await certs.UpdateAsync(cert, ct);
            await revocation.RefreshAsync(ct);
            RebuildCrl(ca, all, clock);
            return Results.Ok(new { revoked = false, serialNumber = cert.SerialNumber });
        });

        // Bulk revoke / restore (mass actions from the console). The CRL rebuild
        // and revocation refresh run ONCE for the whole batch, not per cert, and
        // the dropped-connection counts are summed. Unknown/already-in-state
        // serials are skipped silently so a partial selection still succeeds.
        api.MapPost("/certs/revoke", async (
            BulkCertRequest req, DevCertificateAuthority ca, IAdminStore<IssuedCertificate> certs,
            ICertificateRevocationService revocation, IConnectionRegistry registry, ISystemClock clock,
            CancellationToken ct) =>
        {
            var all = (await certs.ListAsync(ct)).ToList();
            var targets = Select(all, req.Serials);
            var dropped = 0;
            foreach (var cert in targets)
            {
                if (!cert.Revoked)
                {
                    cert.Revoked = true;
                    cert.RevokedAt = clock.UtcNow;
                    await certs.UpdateAsync(cert, ct);
                }
                dropped += registry.DisconnectBySerial(cert.SerialNumber);
            }
            await revocation.RefreshAsync(ct);
            RebuildCrl(ca, all, clock);
            return Results.Ok(new { revoked = targets.Count, connectionsDropped = dropped });
        });

        api.MapPost("/certs/unrevoke", async (
            BulkCertRequest req, DevCertificateAuthority ca, IAdminStore<IssuedCertificate> certs,
            ICertificateRevocationService revocation, ISystemClock clock, CancellationToken ct) =>
        {
            var all = (await certs.ListAsync(ct)).ToList();
            var targets = Select(all, req.Serials);
            foreach (var cert in targets.Where(c => c.Revoked))
            {
                cert.Revoked = false;
                cert.RevokedAt = null;
                await certs.UpdateAsync(cert, ct);
            }
            await revocation.RefreshAsync(ct);
            RebuildCrl(ca, all, clock);
            return Results.Ok(new { unrevoked = targets.Count });
        });

        // Delete an issued-cert record. Only revoked or expired certs may be
        // deleted: removing an ACTIVE cert's row would leave a certificate that
        // still passes the mTLS handshake with no trace in the registry.
        api.MapDelete("/certs/{serial}", async (
            string serial, DevCertificateAuthority ca, IAdminStore<IssuedCertificate> certs,
            ICertificateRevocationService revocation, ISystemClock clock, CancellationToken ct) =>
        {
            var all = (await certs.ListAsync(ct)).ToList();
            var cert = all.FirstOrDefault(c =>
                ConnectionRegistry.Normalize(c.SerialNumber) == ConnectionRegistry.Normalize(serial) || c.Id == serial);
            if (cert is null)
            {
                return Results.NotFound(new { error = $"certificate {serial} not found" });
            }

            if (!cert.Revoked && cert.NotAfter > clock.UtcNow)
            {
                return Results.Conflict(new { error = "certificate is still active — revoke it before deleting" });
            }

            await certs.DeleteAsync(cert.Id, ct);
            await revocation.RefreshAsync(ct);
            RebuildCrl(ca, all.Where(c => c.Id != cert.Id).ToList(), clock);
            return Results.Ok(new { deleted = true, serialNumber = cert.SerialNumber });
        });

        // The signed X.509 CRL (PEM) — for clients/peers that check it.
        api.MapGet("/certs/crl", (DevCertificateAuthority ca) =>
            ca.CrlPemOrNull() is { } pem
                ? Results.Text(pem, "application/x-pem-file")
                : Results.Text("", "application/x-pem-file"));

        // Live streaming connections (for the console): who is connected and with
        // which cert, so an admin can see what a revoke/delete will drop.
        api.MapGet("/connections", (IConnectionRegistry registry) => Results.Ok(registry.List()));

        // DELETE /api/eud lives in OtsEudEndpoints: the path is on the auth
        // middleware's OTS pass-through list (GET /api/eud parity), so the
        // delete carries its own guard there instead of the Bearer gate here.

        // --- first-run setup wizard ---
        api.MapGet("/setup/status", async (IAdminStore<User> users, CancellationToken ct) =>
        {
            var all = await users.ListAsync(ct);
            var admins = all.Count(u => u.Role == "administrator");
            return Results.Ok(new
            {
                configured = admins > 0,
                userCount = all.Count,
                adminCount = admins,
                caReady = true,
            });
        });
        api.MapPost("/setup/admin", async (CreateAdminRequest req, IAdminStore<User> users, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username))
            {
                return Results.BadRequest(new { error = "username is required" });
            }

            // First-run only: refuse once an administrator already exists.
            if ((await users.ListAsync(ct)).Any(u => u.Role == "administrator"))
            {
                return Results.Json(new { error = "setup already complete" }, statusCode: 403);
            }

            var admin = new User
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Username = req.Username.Trim(),
                DisplayName = req.DisplayName ?? req.Username.Trim(),
                Role = "administrator",
                Enabled = true,
                CreatedAt = clock.UtcNow,
                PasswordHash = string.IsNullOrEmpty(req.Password) ? null : PasswordHasher.Hash(req.Password),
            };
            await users.AddAsync(admin, ct);
            return Results.Created($"/api/users/{admin.Id}", admin);
        });

        // First-run certificate choices: enrollment/web cert mode (self-signed,
        // auto Let's Encrypt, or custom-later) + direct HTTPS web access. Only
        // answerable while no administrator exists, like /setup/admin.
        api.MapPost("/setup/publiccert", async (
            SetupPublicCertRequest req, FrostTak.Application.Admin.IAdminStore<User> users,
            FtTakOptions options, Security.AcmeService acme, CancellationToken ct) =>
        {
            if ((await users.ListAsync(ct)).Any(u => u.Role == "administrator"))
            {
                return Results.Json(new { error = "setup already complete" }, statusCode: 403);
            }

            var mode = (req.Mode ?? "selfsigned").ToLowerInvariant();
            if (mode is not ("selfsigned" or "acme" or "custom"))
            {
                return Results.BadRequest(new { error = "mode must be selfsigned, acme or custom" });
            }

            if (mode == "acme")
            {
                if (string.IsNullOrWhiteSpace(req.AcmeDomain) || string.IsNullOrWhiteSpace(req.AcmeEmail))
                {
                    return Results.BadRequest(new { error = "Let's Encrypt needs a public DNS name and a contact email" });
                }

                if (req.AcmeTermsAccepted != true)
                {
                    return Results.BadRequest(new { error = "the Let's Encrypt terms of service must be accepted" });
                }

                options.PublicCert.AcmeDomain = req.AcmeDomain.Trim();
                options.PublicCert.AcmeEmail = req.AcmeEmail.Trim();
                options.PublicCert.AcmeTermsAccepted = true;
            }

            options.PublicCert.Mode = mode;
            if (req.WebAccess is { } web)
            {
                options.PublicCert.WebAccess = web;
            }

            PersistSection(options, "PublicCert", System.Text.Json.JsonSerializer.SerializeToNode(options.PublicCert));
            if (mode == "acme")
            {
                acme.Kick();
            }

            return Results.Ok(new { options.PublicCert.Mode, options.PublicCert.WebAccess });
        });

        // Configure + (re)generate the certificate authority with branded subject fields.
        api.MapPost("/setup/ca", async (HttpContext ctx, CaSettingsRequest req, DevCertificateAuthority ca, IAdminStore<User> users, CancellationToken ct) =>
        {
            // Regenerating the CA invalidates every already-issued client
            // certificate (a full re-enrollment event), so after first-run it is
            // an administrator-only action — never anonymous. This path stays on
            // the public allowlist so the setup wizard can reach it before any
            // user exists; the guard closes it the moment an admin is created.
            if ((await users.ListAsync(ct)).Any(u => u.Role == "administrator") && !AuthMiddleware.IsAdmin(ctx))
            {
                return Results.Json(new { error = "setup already complete" }, statusCode: 403);
            }

            var info = ca.GenerateCa(new CaSettings(
                CommonName: string.IsNullOrWhiteSpace(req.CommonName) ? "FT-TAK CA" : req.CommonName,
                Organization: req.Organization,
                OrganizationalUnit: req.OrganizationalUnit,
                Locality: req.Locality,
                State: req.State,
                Country: req.Country,
                Hostname: req.Hostname));
            return Results.Ok(new { subject = info.Subject, notBefore = info.NotBefore, notAfter = info.NotAfter });
        });
    }

    // Same settings.json overlay mechanism as SettingsEndpoints/NetworkEndpoints.
    private static void PersistSection(FtTakOptions options, string key, System.Text.Json.Nodes.JsonNode? value)
    {
        try
        {
            var path = Path.Combine(options.DataDir, "settings.json");
            System.Text.Json.Nodes.JsonObject root =
                File.Exists(path) && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) is System.Text.Json.Nodes.JsonObject existing
                    ? existing
                    : [];
            if (root[FtTakOptions.SectionName] is not System.Text.Json.Nodes.JsonObject section)
            {
                section = [];
                root[FtTakOptions.SectionName] = section;
            }

            section[key] = value;
            File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // best effort; the live options already carry the change
        }
    }

    private static void RebuildCrl(DevCertificateAuthority ca, IEnumerable<IssuedCertificate> all, ISystemClock clock) =>
        ca.BuildCrl(
            all.Where(c => c.Revoked).Select(c => (c.SerialNumber, clock.UtcNow)),
            clock.UtcNow);

    // The certs in `all` matching any requested serial (normalized) or record id.
    private static List<IssuedCertificate> Select(List<IssuedCertificate> all, List<string>? serials)
    {
        if (serials is null || serials.Count == 0)
        {
            return [];
        }

        var norm = serials.Select(ConnectionRegistry.Normalize).ToHashSet();
        var ids = serials.ToHashSet(StringComparer.Ordinal);
        return all.Where(c => norm.Contains(ConnectionRegistry.Normalize(c.SerialNumber)) || ids.Contains(c.Id)).ToList();
    }

    private static string NormalizeRole(string? role) => role switch
    {
        "administrator" => "administrator",
        "viewer" => "viewer",
        _ => "operator",
    };
}

internal sealed record CreateUserRequest(string Username, string? DisplayName, string? Role, bool? Enabled, string? Password);

internal sealed record SetPasswordRequest(string Password);

internal sealed record IssueCertRequest(string CommonName, string? Username = null);

internal sealed record BulkCertRequest(List<string>? Serials);

internal sealed record CreateAdminRequest(string Username, string? DisplayName, string? Password);

internal sealed record SetupPublicCertRequest(
    string? Mode, string? AcmeDomain, string? AcmeEmail, bool? AcmeTermsAccepted, bool? WebAccess);

internal sealed record CaSettingsRequest(
    string? CommonName, string? Organization, string? OrganizationalUnit,
    string? Locality, string? State, string? Country, string? Hostname);
