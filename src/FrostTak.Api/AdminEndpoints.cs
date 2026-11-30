using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Access;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Federation;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Missions;
using FrostTak.Domain.Plugins;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// Admin-console REST (camelCase JSON): the dev identity stub, dashboard stats,
/// and create/list for the five admin contexts (missions, federations, data
/// packages, roles, plugins). Each context persists through the generic
/// <see cref="IAdminStore{T}"/>.
/// </summary>
public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // --- dashboard stats ---
        api.MapGet("/stats", async (
            IDbContextFactory<TakDbContext> factory, FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var since = clock.UtcNow.AddSeconds(-options.PresenceWindowSeconds);
            return Results.Ok(new
            {
                eudsOnline = await db.Euds.CountAsync(e => e.LastSeen >= since, ct),
                cotStored = await db.CotEvents.CountAsync(ct),
                missions = await db.Missions.CountAsync(ct),
                federations = await db.Federations.CountAsync(ct),
                dataPackages = await db.DataPackages.CountAsync(ct),
                groups = await db.Groups.CountAsync(ct),
                plugins = await db.Plugins.CountAsync(ct),
                users = await db.Users.CountAsync(ct),
                certificates = await db.IssuedCertificates.CountAsync(ct),
            });
        });

        // --- missions (Data Sync) ---
        api.MapGet("/missions", async (IAdminStore<Mission> store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)));
        api.MapGet("/missions/{id}", async (string id, IAdminStore<Mission> store, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } m ? Results.Ok(m) : Results.NotFound());
        api.MapPost("/missions", async (CreateMissionRequest req, IAdminStore<Mission> store, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var mission = new Mission
            {
                // Full UUID: ATAK parses mission guid as java.util.UUID and
                // silently drops missions whose guid is not one.
                Id = Guid.NewGuid().ToString(),
                Name = req.Name.Trim(),
                Description = req.Description,
                Tool = string.IsNullOrWhiteSpace(req.Tool) ? "public" : req.Tool!,
                CreatorUid = req.CreatorUid,
                CreateTime = clock.UtcNow,
            };
            await store.AddAsync(mission, ct);
            return Results.Created($"/api/missions/{mission.Id}", mission);
        });
        api.MapPut("/missions/{id}", async (string id, UpdateMissionRequest req, IAdminStore<Mission> store, CancellationToken ct) =>
        {
            var mission = await store.GetAsync(id, ct);
            if (mission is null)
            {
                return Results.NotFound();
            }

            // Name is immutable: mission items and client subscriptions are keyed
            // by name, renaming would orphan them.
            if (req.Description is not null)
            {
                mission.Description = req.Description;
            }

            if (!string.IsNullOrWhiteSpace(req.Tool))
            {
                mission.Tool = req.Tool!;
            }

            await store.UpdateAsync(mission, ct);
            return Results.Ok(mission);
        });
        api.MapDelete("/missions/{id}", async (string id, IAdminStore<Mission> store, CancellationToken ct) =>
            await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        // --- federations ---
        api.MapGet("/federations", async (IAdminStore<FederationConnection> store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)));
        api.MapPost("/federations", async (CreateFederationRequest req, IAdminStore<FederationConnection> store, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Host))
            {
                return Results.BadRequest(new { error = "name and host are required" });
            }

            var fed = new FederationConnection
            {
                Id = NewId(),
                Name = req.Name.Trim(),
                Host = req.Host.Trim(),
                Port = req.Port is > 0 ? req.Port : 9000,
                Protocol = string.IsNullOrWhiteSpace(req.Protocol) ? "v1" : req.Protocol!,
                Enabled = req.Enabled,
                Status = "disconnected",
                CreatedAt = clock.UtcNow,
            };
            await store.AddAsync(fed, ct);
            return Results.Created($"/api/federations/{fed.Id}", fed);
        });
        api.MapPut("/federations/{id}", async (string id, UpdateFederationRequest req, IAdminStore<FederationConnection> store, CancellationToken ct) =>
        {
            var fed = await store.GetAsync(id, ct);
            if (fed is null)
            {
                return Results.NotFound();
            }

            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                fed.Name = req.Name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(req.Host))
            {
                fed.Host = req.Host.Trim();
            }

            if (req.Port is > 0)
            {
                fed.Port = req.Port.Value;
            }

            if (!string.IsNullOrWhiteSpace(req.Protocol))
            {
                fed.Protocol = req.Protocol!;
            }

            if (req.Enabled is not null)
            {
                fed.Enabled = req.Enabled.Value;
            }

            await store.UpdateAsync(fed, ct);
            return Results.Ok(fed);
        });
        api.MapDelete("/federations/{id}", async (string id, IAdminStore<FederationConnection> store, CancellationToken ct) =>
            await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        // --- data packages (RBAC-scoped) ---
        api.MapGet("/datapackages", async (IAdminStore<DataPackage> store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)));
        api.MapPost("/datapackages", async (CreateDataPackageRequest req, IAdminStore<DataPackage> store, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            if ((req.InstallOnEnrollment == true || req.InstallOnConnection == true)
                && req.Name.Trim().EndsWith("_CONFIG.zip", StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "a connection/_CONFIG package can't be installed on enrollment or connection" });
            }

            var pkg = new DataPackage
            {
                Id = NewId(),
                Name = req.Name.Trim(),
                Hash = req.Hash,
                SizeBytes = req.SizeBytes ?? 0,
                MimeType = req.MimeType,
                Groups = CleanGroups(req.Groups, req.Group),
                CreatedAt = clock.UtcNow,
                InstallOnEnrollment = req.InstallOnEnrollment ?? false,
                InstallOnConnection = req.InstallOnConnection ?? false,
                PublishTime = clock.UtcNow,
            };
            await store.AddAsync(pkg, ct);
            return Results.Created($"/api/datapackages/{pkg.Id}", pkg);
        });

        // Upload an actual file: hash (SHA-256), size and mime are derived
        // server-side and the blob is stored content-addressed in the data dir.
        api.MapPost("/datapackages/upload", async (
            HttpContext ctx, HttpRequest request, IAdminStore<DataPackage> store, FtTakOptions options,
            ISystemClock clock, Events.AuditLog audit, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "multipart/form-data expected" });
            }

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "a non-empty file is required" });
            }

            var dir = Path.Combine(options.DataDir, "datapackages");
            Directory.CreateDirectory(dir);

            var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            await using (var fs = File.Create(tmp))
            await using (var crypto = new System.Security.Cryptography.CryptoStream(fs, sha, System.Security.Cryptography.CryptoStreamMode.Write))
            {
                await using var src = file.OpenReadStream();
                await src.CopyToAsync(crypto, ct);
                await crypto.FlushFinalBlockAsync(ct);
                hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            }

            var finalPath = Path.Combine(dir, hash);
            if (File.Exists(finalPath))
            {
                File.Delete(tmp); // identical content already stored (dedup)
            }
            else
            {
                File.Move(tmp, finalPath);
            }

            // Groups come as repeated "groups" fields or a legacy single "group".
            var formGroups = form["groups"].Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g!).ToList();
            var pkg = new DataPackage
            {
                Id = NewId(),
                Name = string.IsNullOrWhiteSpace(file.FileName) ? "package" : file.FileName,
                Hash = hash,
                SizeBytes = file.Length,
                MimeType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                Groups = CleanGroups(formGroups, form["group"].ToString()),
                CreatedAt = clock.UtcNow,
                PublishTime = clock.UtcNow,
            };
            await store.AddAsync(pkg, ct);
            audit.Record(ctx.Items["username"] as string ?? "system", "package.upload", pkg.Name,
                $"{pkg.SizeBytes:N0} bytes via admin upload");
            return Results.Created($"/api/datapackages/{pkg.Id}", pkg);
        }).DisableAntiforgery();

        api.MapGet("/datapackages/{id}/download", async (
            HttpContext ctx, string id, IAdminStore<DataPackage> store, FtTakOptions options,
            Events.AuditLog audit, CancellationToken ct) =>
        {
            if (await store.GetAsync(id, ct) is not { Hash: { Length: > 0 } hash } pkg)
            {
                return Results.NotFound();
            }

            var path = Path.Combine(options.DataDir, "datapackages", hash);
            if (!File.Exists(path))
            {
                return Results.NotFound(new { error = "blob missing" });
            }

            audit.Record(ctx.Items["username"] as string ?? "system", "package.download", pkg.Name,
                "via admin download");
            return Results.File(path, pkg.MimeType ?? "application/octet-stream", pkg.Name);
        });

        api.MapPut("/datapackages/{id}", async (string id, UpdateDataPackageRequest req, IAdminStore<DataPackage> store, ISystemClock clock, CancellationToken ct) =>
        {
            var pkg = await store.GetAsync(id, ct);
            if (pkg is null)
            {
                return Results.NotFound();
            }

            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                pkg.Name = req.Name.Trim();
            }

            if (req.Groups is not null || req.Group is not null)
            {
                pkg.Groups = CleanGroups(req.Groups, req.Group);
                pkg.Group = null; // migrate off the legacy single-group field
            }

            // Auto-install flags. The generated connection/_CONFIG package must
            // never be pushed on enroll/connect — that would loop the enrollment.
            var wantEnroll = req.InstallOnEnrollment ?? pkg.InstallOnEnrollment;
            var wantConnect = req.InstallOnConnection ?? pkg.InstallOnConnection;
            if ((wantEnroll || wantConnect)
                && pkg.Name.EndsWith("_CONFIG.zip", StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "a connection/_CONFIG package can't be installed on enrollment or connection" });
            }

            if (wantEnroll != pkg.InstallOnEnrollment || wantConnect != pkg.InstallOnConnection)
            {
                pkg.InstallOnEnrollment = wantEnroll;
                pkg.InstallOnConnection = wantConnect;
                pkg.PublishTime = clock.UtcNow; // re-enter ATAK's syncSecago delta window
            }

            await store.UpdateAsync(pkg, ct);
            return Results.Ok(pkg);
        });
        api.MapDelete("/datapackages/{id}", async (
            string id, IAdminStore<DataPackage> store, FtTakOptions options, CancellationToken ct) =>
        {
            var pkg = await store.GetAsync(id, ct);
            if (pkg is null)
            {
                return Results.NotFound();
            }

            await store.DeleteAsync(id, ct);

            // The blob store is content-addressed (uploads dedup by hash), so the
            // file goes only when no other record still references it. The hex
            // check keeps an admin-supplied hash from ever acting as a path.
            if (pkg.Hash is { Length: 64 } hash && hash.All(Uri.IsHexDigit)
                && !(await store.ListAsync(ct)).Any(p => p.Hash == hash))
            {
                var path = Path.Combine(options.DataDir, "datapackages", hash.ToLowerInvariant());
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            return Results.NoContent();
        });

        // --- access control: roles (RBAC) ---
        // /api/groups is the OTS-compat surface (OtsGroupEndpoints); the native
        // console manages the same Group store through /api/channels.
        api.MapGet("/roles", async (IAdminStore<Role> store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)));
        api.MapPost("/roles", async (CreateRoleRequest req, IAdminStore<Role> store, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var name = req.Name.Trim();
            if (await store.GetAsync(name, ct) is not null)
            {
                return Results.Conflict(new { error = $"role '{name}' already exists" });
            }

            var role = new Role { Id = name, Name = name, Description = req.Description };
            await store.AddAsync(role, ct);
            return Results.Created($"/api/roles/{role.Id}", role);
        });
        api.MapPut("/roles/{id}", async (string id, UpdateRoleRequest req, IAdminStore<Role> store, CancellationToken ct) =>
        {
            // Id equals Name, so only the description is editable.
            var role = await store.GetAsync(id, ct);
            if (role is null)
            {
                return Results.NotFound();
            }

            role.Description = req.Description;
            await store.UpdateAsync(role, ct);
            return Results.Ok(role);
        });
        api.MapDelete("/roles/{id}", async (
            string id, IAdminStore<Role> store, IAdminStore<User> users, CancellationToken ct) =>
        {
            if (BuiltinRoles.Contains(id))
            {
                return Results.BadRequest(new { error = $"'{id}' is a built-in role and can't be deleted" });
            }

            var holders = (await users.ListAsync(ct)).Count(u => string.Equals(u.Role, id, StringComparison.OrdinalIgnoreCase));
            if (holders > 0)
            {
                return Results.Conflict(new { error = $"{holders} user(s) still have the '{id}' role" });
            }

            return await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();
        });

        // Plugins moved to PluginsEndpoints: real lifecycle (built-in defaults,
        // .zip upload/load, toggle = start/stop, settings) instead of registry CRUD.
    }

    private static readonly HashSet<string> BuiltinRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "administrator",
        "operator",
        "viewer",
    };

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>Normalise a group list (+ optional legacy single group) — trimmed, de-duped, non-empty.</summary>
    private static List<string> CleanGroups(IEnumerable<string>? groups, string? legacy)
    {
        var set = new List<string>();
        foreach (var g in (groups ?? []).Concat(legacy is null ? [] : [legacy]))
        {
            var t = g?.Trim();
            if (!string.IsNullOrEmpty(t) && !set.Contains(t, StringComparer.OrdinalIgnoreCase))
            {
                set.Add(t);
            }
        }

        return set;
    }
}

internal sealed record CreateMissionRequest(string Name, string? Description, string? Tool, string? CreatorUid);

internal sealed record UpdateMissionRequest(string? Description, string? Tool);

internal sealed record UpdateFederationRequest(string? Name, string? Host, int? Port, string? Protocol, bool? Enabled);

internal sealed record UpdateDataPackageRequest(
    string? Name, string? Group, List<string>? Groups, bool? InstallOnEnrollment, bool? InstallOnConnection);

internal sealed record UpdateRoleRequest(string? Description);

internal sealed record CreateFederationRequest(string Name, string Host, int Port, string? Protocol, bool Enabled);

internal sealed record CreateDataPackageRequest(
    string Name, string? Hash, long? SizeBytes, string? MimeType, string? Group, List<string>? Groups,
    bool? InstallOnEnrollment, bool? InstallOnConnection);

internal sealed record CreateRoleRequest(string Name, string? Description);

