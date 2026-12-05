using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using FrostTak.Api.Security;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Options;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Delivery;
using FrostTak.Domain.Packages;
using FrostTak.Domain.Profiles;
using FrostTak.Infrastructure.Persistence;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api;

/// <summary>
/// Device profiles, wire-compatible with OpenTAKServer: ATAK fetches
/// <c>/Marti/api/tls/profile/enrollment</c> right after certificate enrollment
/// and <c>/Marti/api/device/profile/connection</c> (with <c>syncSecago</c>/
/// <c>clientUid</c>) on connect. The profile is a mission-package zip holding a
/// <c>preference.pref</c> (update-server wiring + admin-defined preference
/// entries), the CA truststore, and any APKs flagged install-on-enrollment /
/// -connection. Admin CRUD manages the preference entries; storage is a JSON
/// file under the data dir (no DB migration).
/// </summary>
public static class DeviceProfileEndpoints
{
    // Same fixed folder id OTS uses inside profile packages.
    private const string Folder = "5c2bfcae3d98c9f4d262172df99ebac5";

    public static void MapDeviceProfileEndpoints(this WebApplication app, FtTakOptions options)
    {
        var repo = new JsonFileRepository<DeviceProfile>(Path.Combine(options.DataDir, "profiles", "profiles.json"));
        var packages = UpdateServerEndpoints.PackageRepository(options);
        var packagesDir = Path.Combine(options.DataDir, "packages");

        // --- device-facing (Marti; outside the /api bearer gate) ---

        var enrollmentHandler = async (
            HttpContext ctx, HttpRequest request, DevCertificateAuthority ca,
            Application.Admin.IAdminStore<Domain.Access.GroupMember> groupMembers,
            Application.Admin.IAdminStore<DataPackage> dataPackages,
            Microsoft.EntityFrameworkCore.IDbContextFactory<TakDbContext> dbf,
            Events.AuditLog audit, CancellationToken ct) =>
        {
            var groups = await CallerGroupsAsync(ctx, groupMembers, dbf, clientUid: null, ct);
            var entries = SelectProfiles(
                repo.List().Where(p => p.Active && p.Enrollment && p.EudUid is null), groups, clientUid: null);
            var apks = packages.List().Where(p => p.InstallOnEnrollment).ToList();
            // Data packages flagged install-on-enrollment, RBAC-scoped to the
            // caller's groups (no syncSecago at enrollment — this is the one-shot
            // first fetch). Mirrors OTS DataPackage.install_on_enrollment.
            var dps = SelectDataPackages(
                await dataPackages.ListAsync(ct), d => d.InstallOnEnrollment, cutoff: null, groups);
            // Server map sources ride along on enrollment (OTS: OTS_PROFILE_MAP_SOURCES)
            // so a freshly enrolled ATAK imports the same imagery the web map has —
            // unless disabled server-wide, or opted out per-source.
            var maps = options.Enrollment.DeployMapSources
                ? MapSourceEndpoints.Repository(options).List().Where(m => m.InstallOnEnrollment).ToList()
                : [];
            app.Logger.LogInformation(
                "Enrollment profile for groups [{Groups}]: {Entries} prefs, {Apks} APKs, {Dps} data packages, {Maps} map sources",
                string.Join(",", groups), entries.Count, apks.Count, dps.Count, maps.Count);
            // HEAD is ATAK's existence probe; only audit the actual GET pull so the
            // trail reads one entry per real profile fetch.
            if (HttpMethods.IsGet(request.Method))
            {
                audit.Record(ProfileActor(ctx, clientUid: null), "device.profile.enrollment", "device profile",
                    $"{entries.Count} prefs, {apks.Count} APKs, {dps.Count} data packages, {maps.Count} map sources");
            }

            return ProfileZip(request, options, ca, entries, apks, dps, packagesDir, maps);
        };

        var connectionHandler = async (
            HttpContext ctx, HttpRequest request, DevCertificateAuthority ca, ISystemClock clock,
            Application.Admin.IAdminStore<Domain.Access.GroupMember> groupMembers,
            Application.Admin.IAdminStore<DataPackage> dataPackages,
            Microsoft.EntityFrameworkCore.IDbContextFactory<TakDbContext> dbf,
            Events.AuditLog audit, int? syncSecago, string? clientUid, CancellationToken ct) =>
        {
            var cutoff = syncSecago is > 0 ? clock.UtcNow.AddSeconds(-syncSecago.Value) : (DateTimeOffset?)null;
            var groups = await CallerGroupsAsync(ctx, groupMembers, dbf, clientUid, ct);
            // Connection PREFS are re-applied on every (re)connect: we deliberately
            // ignore ATAK's syncSecago freshness window so the device is always
            // brought back to the desired settings state, not only when a profile
            // changed since its last sync. (Re-importing the same small .pref is
            // idempotent on the client.) APKs still honour syncSecago so large
            // binaries aren't re-pushed on every connect — they install once.
            var entries = SelectProfiles(
                repo.List().Where(p => p.Active && p.Connection),
                groups, clientUid);
            var apks = packages.List()
                .Where(p => p.InstallOnConnection)
                .Where(p => cutoff is null || p.PublishTime >= cutoff)
                .ToList();
            // Data packages flagged install-on-connection. Like APKs, they honour
            // syncSecago (via PublishTime) so a large bundle installs once rather
            // than re-importing on every reconnect. RBAC-scoped to the caller.
            var dps = SelectDataPackages(
                await dataPackages.ListAsync(ct), d => d.InstallOnConnection, cutoff, groups);

            // Per-device receipts, on top of the syncSecago window above: skip
            // anything already sent to THIS device at its current version, so
            // re-sends stop even if the client's own sync state resets
            // (reinstall, cache clear) — the server, not the device, remembers
            // what went out. Prefs are excluded (see comment above: they're
            // deliberately re-applied every connect); only the large,
            // one-shot-by-design items (APKs/data packages) get deduped. Also
            // doubles as the receipt ledger the admin "Devices" page reads.
            await using var deliveryDb = await dbf.CreateDbContextAsync(ct);
            var delivered = !string.IsNullOrEmpty(clientUid)
                ? await deliveryDb.DeviceDeliveries
                    .Where(d => d.EudUid == clientUid)
                    .ToDictionaryAsync(d => (d.ItemType, d.ItemKey), ct)
                : new Dictionary<(string ItemType, string ItemKey), DeviceDelivery>();
            if (!string.IsNullOrEmpty(clientUid))
            {
                apks = apks.Where(a => !IsCurrent(delivered, "apk", a.Id, ApkVersion(a))).ToList();
                dps = dps.Where(d => !IsCurrent(delivered, "datapackage", d.Id, d.Hash!)).ToList();
            }

            app.Logger.LogInformation(
                "Connection profile for {ClientUid} (secago {Secago}, groups [{Groups}]): {Entries} prefs, {Apks} APKs, {Dps} data packages",
                clientUid ?? "?", syncSecago ?? -1, string.Join(",", groups), entries.Count, apks.Count, dps.Count);
            if (HttpMethods.IsGet(request.Method))
            {
                audit.Record(ProfileActor(ctx, clientUid), "device.profile.connection", "device profile",
                    $"{entries.Count} prefs, {apks.Count} APKs, {dps.Count} data packages");

                if (!string.IsNullOrEmpty(clientUid))
                {
                    RecordDelivered(deliveryDb, delivered, clientUid, clock.UtcNow, "profile",
                        entries.Select(e => (e.Id, e.PublishTime.ToString("O"))));
                    RecordDelivered(deliveryDb, delivered, clientUid, clock.UtcNow, "apk",
                        apks.Select(a => (a.Id, ApkVersion(a))));
                    RecordDelivered(deliveryDb, delivered, clientUid, clock.UtcNow, "datapackage",
                        dps.Select(d => (d.Id, d.Hash!)));
                    await deliveryDb.SaveChangesAsync(ct);
                }
            }

            return ProfileZip(request, options, ca, entries, apks, dps, packagesDir, maps: []);
        };

        app.MapMethods("/Marti/api/tls/profile/enrollment", ["GET", "HEAD"], enrollmentHandler);
        app.MapMethods("/Marti/api/device/profile/connection", ["GET", "HEAD"], connectionHandler);
        // OTS also answers the short alias — some ATAK builds call it.
        app.MapMethods("/api/connection", ["GET", "HEAD"], connectionHandler);

        // Per-tool profiles: ATAK requests /Marti/api/device/profile/tool/{tool}
        // on EVERY connect for each registered tool (plugin). We have no
        // tool-scoped content, but the response code matters: ATAK treats 204 as
        // a silent success, whereas a 404 raises a red "Device Profile Failed"
        // notification (only 403 is otherwise tolerated). Return 204 so tools
        // that aren't configured here don't surface a spurious failure.
        app.MapMethods("/Marti/api/device/profile/tool/{tool}", ["GET", "HEAD"], (string tool) =>
            Results.NoContent());

        // --- admin CRUD (bearer-gated under /api) ---

        app.MapGet("/api/profiles", () => Results.Ok(repo.List().OrderBy(p => p.PreferenceKey)));

        // Export: the full profile set as JSON (the frontend offers it as a
        // download). It round-trips through import below, preserving scope,
        // priority and flags.
        app.MapGet("/api/profiles/export", (ISystemClock clock) =>
            Results.Ok(new { exportedAt = clock.UtcNow, profiles = repo.List() }));

        // Import: accepts either a JSON backup ({ profiles:[…] }) or a raw ATAK
        // preference.pref XML ({ pref:"<preferences>…" }). replace=true clears
        // the existing set first. Fixed system keys (update-server wiring) are
        // never imported — they're always injected server-side.
        app.MapPost("/api/profiles/import", (ProfileImportRequest req, ISystemClock clock) =>
        {
            var protectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "appMgmtEnableUpdateServer", "atakUpdateServerUrl", "repoStartupSync",
                "deviceProfileEnableOnConnect", "updateServerCaLocation", "updateServerCaPassword",
                "prefs_enable_channels",
            };

            var incoming = new List<DeviceProfile>();

            if (req.Profiles is { Count: > 0 })
            {
                foreach (var p in req.Profiles)
                {
                    if (string.IsNullOrWhiteSpace(p.PreferenceKey) || protectedKeys.Contains(p.PreferenceKey.Trim()))
                    {
                        continue;
                    }

                    incoming.Add(new DeviceProfile
                    {
                        Id = Guid.NewGuid().ToString(),
                        PreferenceKey = p.PreferenceKey.Trim(),
                        PreferenceValue = p.PreferenceValue ?? "",
                        ValueClass = string.IsNullOrWhiteSpace(p.ValueClass) ? "class java.lang.String" : p.ValueClass,
                        Enrollment = p.Enrollment ?? true,
                        Connection = p.Connection ?? false,
                        Active = p.Active ?? true,
                        EudUid = string.IsNullOrWhiteSpace(p.EudUid) ? null : p.EudUid.Trim(),
                        AssignAll = p.AssignAll ?? (p.Groups is not { Count: > 0 }),
                        Groups = p.Groups?.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).Distinct().ToList() ?? [],
                        Priority = Math.Clamp(p.Priority ?? 500, 0, 1000),
                        PublishTime = clock.UtcNow,
                    });
                }
            }
            else if (!string.IsNullOrWhiteSpace(req.Pref))
            {
                try
                {
                    // <preferences><preference><entry key class>value</entry>…
                    var root = System.Xml.Linq.XElement.Parse(req.Pref);
                    foreach (var e in root.Descendants("entry"))
                    {
                        var key = (string?)e.Attribute("key");
                        if (string.IsNullOrWhiteSpace(key) || protectedKeys.Contains(key.Trim()))
                        {
                            continue;
                        }

                        incoming.Add(new DeviceProfile
                        {
                            Id = Guid.NewGuid().ToString(),
                            PreferenceKey = key.Trim(),
                            PreferenceValue = e.Value,
                            ValueClass = (string?)e.Attribute("class") ?? "class java.lang.String",
                            Enrollment = true,
                            Connection = true,
                            Active = true,
                            AssignAll = true,
                            Priority = 500,
                            PublishTime = clock.UtcNow,
                        });
                    }
                }
                catch (System.Xml.XmlException ex)
                {
                    return Results.BadRequest(new { error = $"invalid preference.pref XML: {ex.Message}" });
                }
            }
            else
            {
                return Results.BadRequest(new { error = "provide 'profiles' (JSON) or 'pref' (preference.pref XML)" });
            }

            if (req.Replace == true)
            {
                foreach (var existing in repo.List().ToList())
                {
                    repo.Remove(p => p.Id == existing.Id);
                }
            }

            foreach (var p in incoming)
            {
                repo.Add(p);
            }

            return Results.Ok(new { imported = incoming.Count, replaced = req.Replace == true });
        });

        // "Preview as device": resolve exactly which preference entries a given
        // user/device would receive — same group/priority/EudUid selection the
        // Marti endpoints run — so an admin can debug delivery from the UI.
        // Returns, per mode, the ordered entries each tagged with its scope and
        // whether it WINS its key (first occurrence after priority ordering).
        app.MapGet("/api/profiles/preview", async (
            string? username, string? clientUid,
            Application.Admin.IAdminStore<Domain.Access.GroupMember> groupMembers, CancellationToken ct) =>
        {
            var groups = string.IsNullOrWhiteSpace(username)
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : (await groupMembers.ListAsync(ct))
                    .Where(m => string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.GroupName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            object View(bool enrollment)
            {
                var ordered = SelectProfiles(
                    repo.List().Where(p => p.Active && (enrollment ? p.Enrollment && p.EudUid is null : p.Connection)),
                    groups, clientUid);
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rows = ordered.Select(p => new
                {
                    key = p.PreferenceKey,
                    value = p.PreferenceValue,
                    scope = p.EudUid is not null ? $"device:{p.EudUid}" : p.AssignAll ? "all" : $"groups:{string.Join("/", p.Groups)}",
                    priority = Math.Clamp(p.Priority, 0, 1000),
                    wins = seenKeys.Add(p.PreferenceKey), // first occurrence per key wins
                }).ToList();
                return rows;
            }

            return Results.Ok(new
            {
                username,
                clientUid,
                groups = groups.OrderBy(g => g).ToList(),
                enrollment = View(true),
                connection = View(false),
            });
        });

        app.MapPost("/api/profiles", (DeviceProfileRequest req, ISystemClock clock) =>
        {
            if (string.IsNullOrWhiteSpace(req.PreferenceKey))
            {
                return Results.BadRequest(new { error = "preferenceKey is required" });
            }

            var profile = new DeviceProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                PreferenceKey = req.PreferenceKey.Trim(),
                PreferenceValue = req.PreferenceValue ?? "",
                ValueClass = string.IsNullOrWhiteSpace(req.ValueClass) ? "class java.lang.String" : req.ValueClass.Trim(),
                Enrollment = req.Enrollment ?? true,
                Connection = req.Connection ?? false,
                Active = req.Active ?? true,
                EudUid = string.IsNullOrWhiteSpace(req.EudUid) ? null : req.EudUid.Trim(),
                AssignAll = req.AssignAll ?? (req.Groups is not { Count: > 0 }),
                Groups = req.Groups?.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).Distinct().ToList() ?? [],
                Priority = Math.Clamp(req.Priority ?? 500, 0, 1000),
                PublishTime = clock.UtcNow,
            };
            repo.Add(profile);
            return Results.Ok(profile);
        });

        app.MapPut("/api/profiles/{id}", (string id, DeviceProfileRequest req, ISystemClock clock) =>
        {
            var found = repo.Update(p => p.Id == id, p =>
            {
                p.PreferenceKey = string.IsNullOrWhiteSpace(req.PreferenceKey) ? p.PreferenceKey : req.PreferenceKey.Trim();
                p.PreferenceValue = req.PreferenceValue ?? p.PreferenceValue;
                p.ValueClass = string.IsNullOrWhiteSpace(req.ValueClass) ? p.ValueClass : req.ValueClass.Trim();
                p.Enrollment = req.Enrollment ?? p.Enrollment;
                p.Connection = req.Connection ?? p.Connection;
                p.Active = req.Active ?? p.Active;
                p.EudUid = req.EudUid is null ? p.EudUid : (req.EudUid.Trim().Length == 0 ? null : req.EudUid.Trim());
                p.AssignAll = req.AssignAll ?? p.AssignAll;
                if (req.Groups is not null)
                {
                    p.Groups = req.Groups.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).Distinct().ToList();
                }

                p.Priority = req.Priority is { } pr ? Math.Clamp(pr, 0, 1000) : p.Priority;
                p.PublishTime = clock.UtcNow;
                return p;
            });
            return found ? Results.Ok() : Results.NotFound();
        });

        app.MapDelete("/api/profiles/{id}", (string id) =>
            repo.Remove(p => p.Id == id) ? Results.Ok(new { deleted = id }) : Results.NotFound());
    }

    /// <summary>
    /// A short actor label for the audit trail when a device pulls its profile:
    /// the mTLS client-cert CN, else the <paramref name="clientUid"/> ATAK sends,
    /// else a placeholder. Cheap and synchronous — no group resolution.
    /// </summary>
    private static string ProfileActor(HttpContext ctx, string? clientUid)
    {
        var cn = ctx.Connection.ClientCertificate?.GetNameInfo(X509NameType.SimpleName, false);
        if (!string.IsNullOrEmpty(cn))
        {
            return cn;
        }

        return string.IsNullOrEmpty(clientUid) ? "(device)" : clientUid;
    }

    /// <summary>
    /// Resolve the calling device's GROUP (team) memberships — people-groups
    /// from Access Control, NOT routing channels. Identity, in precedence
    /// order: mTLS client-cert CN (CN == username by the enrollment invariant)
    /// → HTTP Basic username (what ATAK sends on the cert-less enrollment
    /// port) → the EUD's recorded owner via <paramref name="clientUid"/>.
    /// Unknown callers belong to no group — only AssignAll profiles apply.
    /// </summary>
    private static async Task<HashSet<string>> CallerGroupsAsync(
        HttpContext ctx, Application.Admin.IAdminStore<Domain.Access.GroupMember> groupMembers,
        Microsoft.EntityFrameworkCore.IDbContextFactory<TakDbContext> dbf,
        string? clientUid, CancellationToken ct)
    {
        var user = ctx.Connection.ClientCertificate?.GetNameInfo(X509NameType.SimpleName, false);

        if (string.IsNullOrEmpty(user))
        {
            var header = ctx.Request.Headers.Authorization.ToString();
            if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
                    var sep = decoded.IndexOf(':');
                    if (sep > 0)
                    {
                        user = decoded[..sep];
                    }
                }
                catch (FormatException)
                {
                    // malformed header — stay anonymous
                }
            }
        }

        if (string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(clientUid))
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            user = (await db.Euds.FirstOrDefaultAsync(e => e.Uid == clientUid, ct))?.Username;
        }

        if (string.IsNullOrEmpty(user))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return (await groupMembers.ListAsync(ct))
            .Where(m => string.Equals(m.Username, user, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.GroupName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pick the profiles that target this caller and order them for emission:
    /// Priority ascending (0 = highest wins), ties broken by specificity
    /// (device &gt; group &gt; all) then newest publish. <see cref="ProfileZip"/>
    /// emits each preference key once, first occurrence wins, so the winning
    /// value is deterministic server-side.
    /// </summary>
    internal static List<DeviceProfile> SelectProfiles(
        IEnumerable<DeviceProfile> candidates, HashSet<string> callerGroups, string? clientUid)
    {
        return candidates
            .Where(p => p.EudUid is null || p.EudUid == clientUid)
            .Where(p => p.AssignAll || p.Groups.Any(callerGroups.Contains))
            .OrderBy(p => Math.Clamp(p.Priority, 0, 1000))
            .ThenBy(p => p.EudUid is not null ? 0 : !p.AssignAll ? 1 : 2) // most specific first
            .ThenByDescending(p => p.PublishTime)
            .ToList();
    }

    /// <summary>
    /// Pick the data packages flagged for this profile kind, within ATAK's
    /// <c>syncSecago</c> window (<paramref name="cutoff"/>; null = no window),
    /// that the caller's groups may see. Packages with no stored blob are skipped.
    /// </summary>
    internal static List<DataPackage> SelectDataPackages(
        IEnumerable<DataPackage> all, Func<DataPackage, bool> flagged,
        DateTimeOffset? cutoff, IReadOnlySet<string> callerGroups) =>
        all.Where(flagged)
            .Where(d => !string.IsNullOrEmpty(d.Hash))
            .Where(d => cutoff is null || d.PublishTime >= cutoff)
            .Where(d => CallerGroups.CanSee(d.AssignedGroups, callerGroups))
            .ToList();

    /// <summary>An APK's version stamp for delivery comparison: its content hash if known, else its publish time.</summary>
    internal static string ApkVersion(ProductPackage a) => a.ApkHash ?? a.PublishTime.ToString("O");

    /// <summary>True if <paramref name="delivered"/> already has this item at this exact version.</summary>
    private static bool IsCurrent(
        Dictionary<(string Type, string Key), DeviceDelivery> delivered, string type, string key, string version) =>
        delivered.TryGetValue((type, key), out var d) && d.Version == version;

    /// <summary>
    /// Upsert a receipt per item in <paramref name="items"/> for <paramref name="eudUid"/>,
    /// tracked in <paramref name="delivered"/> so a later lookup in the same request sees it.
    /// Caller SaveChanges once after all item types are recorded.
    /// </summary>
    private static void RecordDelivered(
        TakDbContext db, Dictionary<(string Type, string Key), DeviceDelivery> delivered,
        string eudUid, DateTimeOffset now, string type, IEnumerable<(string Key, string Version)> items)
    {
        foreach (var (key, version) in items)
        {
            if (delivered.TryGetValue((type, key), out var row))
            {
                row.Version = version;
                row.DeliveredAt = now;
            }
            else
            {
                row = new DeviceDelivery
                {
                    Id = Guid.NewGuid().ToString("N"),
                    EudUid = eudUid,
                    ItemType = type,
                    ItemKey = key,
                    Version = version,
                    DeliveredAt = now,
                };
                db.DeviceDeliveries.Add(row);
                delivered[(type, key)] = row;
            }
        }
    }

    /// <summary>
    /// A unique, ATAK-importable file name for a data package inside the profile
    /// zip: the package's own name, sanitised and forced to a <c>.zip</c>
    /// extension, with a numeric suffix if two packages would otherwise collide.
    /// </summary>
    private static string UniqueZipName(DataPackage dp, HashSet<string> used)
    {
        var raw = string.IsNullOrWhiteSpace(dp.Name) ? dp.Hash! : dp.Name;
        var cleaned = string.Concat(raw.Select(c =>
            char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' ? c : '_')).Trim();
        if (cleaned.Length == 0)
        {
            cleaned = dp.Hash!;
        }

        if (!cleaned.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            cleaned += ".zip";
        }

        var name = cleaned;
        var stem = name[..^4]; // strip ".zip"
        var n = 2;
        while (!used.Add(name))
        {
            name = $"{stem}-{n++}.zip";
        }

        return name;
    }

    private static IResult ProfileZip(
        HttpRequest request, FtTakOptions options, DevCertificateAuthority ca,
        IReadOnlyList<DeviceProfile> entries, IReadOnlyList<ProductPackage> apks,
        IReadOnlyList<DataPackage> dataPackages, string packagesDir,
        IReadOnlyList<Domain.Maps.MapSource> maps)
    {
        var host = !string.IsNullOrWhiteSpace(options.BaseHostname) ? options.BaseHostname : request.Host.Host;

        // Resolve unique, ATAK-importable (.zip) entry names for the bundled data
        // packages once, so the manifest and the zip body agree on filenames.
        var dpDir = Path.Combine(options.DataDir, "datapackages");
        var dpEntries = new List<(DataPackage Dp, string Entry)>();
        var dpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in dataPackages)
        {
            // Only reference blobs actually present on disk, so the manifest never
            // lists a content entry the zip body doesn't carry.
            if (!string.IsNullOrEmpty(dp.Hash) && File.Exists(Path.Combine(dpDir, dp.Hash)))
            {
                dpEntries.Add((dp, UniqueZipName(dp, dpNames)));
            }
        }

        var pref = new StringBuilder();
        pref.Append("<?xml version='1.0' standalone='yes'?><preferences>");
        pref.Append("<preference version=\"1\" name=\"com.atakmap.app_preferences\">");
        AddEntry(pref, "appMgmtEnableUpdateServer", "class java.lang.Boolean", "true");
        AddEntry(pref, "atakUpdateServerUrl", "class java.lang.String",
            $"https://{host}:{options.Enrollment.SecureApiPort}/api/packages");
        AddEntry(pref, "repoStartupSync", "class java.lang.Boolean", "true");
        AddEntry(pref, "deviceProfileEnableOnConnect", "class java.lang.Boolean", "true");
        AddEntry(pref, "updateServerCaLocation", "class java.lang.String",
            "/storage/emulated/0/atak/cert/truststore-root.p12");
        AddEntry(pref, "updateServerCaPassword", "class java.lang.String", "atakatak");
        // Channels UI wiring, as OTS sends it (host-scoped enable + global flag).
        AddEntry(pref, $"prefs_enable_channels_host-{host}", "class java.lang.String", "true");
        AddEntry(pref, "prefs_enable_channels", "class java.lang.String", "true");

        // Entries arrive priority-ordered (SelectProfiles); emit each key once,
        // first occurrence wins — so priority 0 beats 500 beats 1000, and no
        // profile can override the fixed update-server wiring above.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "appMgmtEnableUpdateServer", "atakUpdateServerUrl", "repoStartupSync",
            "deviceProfileEnableOnConnect", "updateServerCaLocation", "updateServerCaPassword",
            $"prefs_enable_channels_host-{host}", "prefs_enable_channels",
        };
        foreach (var e in entries)
        {
            if (seen.Add(e.PreferenceKey))
            {
                AddEntry(pref, e.PreferenceKey, e.ValueClass, e.PreferenceValue);
            }
        }

        pref.Append("</preference></preferences>");

        var manifest = new StringBuilder();
        manifest.Append("<MissionPackageManifest version=\"2\"><Configuration>");
        manifest.Append($"<Parameter name=\"uid\" value=\"{Guid.NewGuid()}\"/>");
        manifest.Append("<Parameter name=\"name\" value=\"Device Profile\"/>");
        manifest.Append("<Parameter name=\"onReceiveDelete\" value=\"true\"/>");
        manifest.Append("</Configuration><Contents>");
        manifest.Append($"<Content ignore=\"false\" zipEntry=\"{Folder}/preference.pref\"/>");
        manifest.Append($"<Content ignore=\"false\" zipEntry=\"{Folder}/truststore-root.p12\"/>");
        foreach (var apk in apks)
        {
            manifest.Append($"<Content ignore=\"false\" zipEntry=\"{Folder}/{X(apk.FileName)}\"/>");
        }
        foreach (var (_, entry) in dpEntries)
        {
            manifest.Append($"<Content ignore=\"false\" zipEntry=\"{Folder}/{X(entry)}\"/>");
        }

        var mapEntries = new List<(string Entry, string Xml)>();
        foreach (var m in maps)
        {
            var safe = string.Concat(m.Name.Where(char.IsLetterOrDigit));
            if (safe.Length == 0)
            {
                safe = m.Id;
            }

            var entryName = $"maps/{safe}.xml";
            if (mapEntries.Any(e => e.Entry == entryName))
            {
                continue;
            }

            mapEntries.Add((entryName, MapSourceEndpoints.BuildXml(m)));
            manifest.Append($"<Content ignore=\"false\" zipEntry=\"{X(entryName)}\"/>");
        }

        manifest.Append("</Contents></MissionPackageManifest>");

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "MANIFEST/manifest.xml", Encoding.UTF8.GetBytes(manifest.ToString()));
            WriteEntry(zip, $"{Folder}/preference.pref", Encoding.UTF8.GetBytes(pref.ToString()));
            WriteEntry(zip, $"{Folder}/truststore-root.p12", ca.TruststorePfx());
            foreach (var (entryName, xml) in mapEntries)
            {
                WriteEntry(zip, entryName, Encoding.UTF8.GetBytes(xml));
            }
            foreach (var apk in apks)
            {
                var path = Path.Combine(packagesDir, Path.GetFileName(apk.FileName));
                if (File.Exists(path))
                {
                    zip.CreateEntryFromFile(path, $"{Folder}/{apk.FileName}");
                }
            }
            // Each flagged data package is embedded whole (it is itself a mission
            // package zip); ATAK recursively imports the nested package. The blob
            // is stored content-addressed under its hash on disk.
            foreach (var (dp, entry) in dpEntries)
            {
                var path = Path.Combine(options.DataDir, "datapackages", dp.Hash!);
                if (File.Exists(path))
                {
                    zip.CreateEntryFromFile(path, $"{Folder}/{entry}");
                }
            }
        }

        return Results.File(ms.ToArray(), "application/zip", "profile.zip");
    }

    private static void AddEntry(StringBuilder sb, string key, string valueClass, string value) =>
        sb.Append($"<entry key=\"{X(key)}\" class=\"{X(valueClass)}\">{X(value)}</entry>");

    private static void WriteEntry(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}

internal sealed record DeviceProfileRequest(
    string? PreferenceKey,
    string? PreferenceValue,
    string? ValueClass,
    bool? Enrollment,
    bool? Connection,
    bool? Active,
    string? EudUid,
    bool? AssignAll,
    List<string>? Groups,
    int? Priority);

internal sealed record ProfileImportRequest(
    List<DeviceProfileRequest>? Profiles,
    string? Pref,
    bool? Replace);
