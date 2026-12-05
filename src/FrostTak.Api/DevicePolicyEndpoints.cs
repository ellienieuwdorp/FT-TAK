using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Delivery;
using FrostTak.Domain.Pki;
using FrostTak.Domain.Profiles;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// MDM-style read model for one device: what it's assigned (data packages,
/// APKs, device-profile entries, map sources, channel grants) versus what it
/// has actually been sent, per <see cref="DeviceDelivery"/>. Backs the
/// "Devices" admin page's per-device drill-down. Enrollment-only items (map
/// sources, and anything pushed before the device has a known UID) have no
/// receipt — they're flagged <c>tracked:false</c> rather than guessed at.
/// </summary>
public static class DevicePolicyEndpoints
{
    public static void MapDevicePolicyEndpoints(this WebApplication app, FtTakOptions options)
    {
        app.MapGet("/api/devices/{uid}/policy", async (
            string uid,
            IDbContextFactory<TakDbContext> dbf,
            IAdminStore<DataPackage> dataPackages,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<IssuedCertificate> certs,
            IAdminStore<Domain.Access.UserChannel> userChannels,
            IAdminStore<Domain.Access.DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            CancellationToken ct) =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var eud = await db.Euds.AsNoTracking().FirstOrDefaultAsync(e => e.Uid == uid, ct);
            var username = eud?.Username;

            var groups = string.IsNullOrEmpty(username)
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : (await groupMembers.ListAsync(ct))
                    .Where(m => string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.GroupName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var delivered = await db.DeviceDeliveries.AsNoTracking()
                .Where(d => d.EudUid == uid)
                .ToDictionaryAsync(d => (d.ItemType, d.ItemKey), ct);

            object Row(string id, string name, string type, string? version, bool viaEnrollment, bool viaConnection, bool tracked = true)
            {
                var assignedVia = viaEnrollment && viaConnection ? "both" : viaEnrollment ? "enrollment" : "connection";
                if (!tracked || version is null)
                {
                    return new { id, name, assignedVia, lastDelivered = (DateTimeOffset?)null, status = "not-tracked" };
                }

                delivered.TryGetValue((type, id), out var d);
                var status = d is null ? "pending" : d.Version == version ? "up-to-date" : "stale";
                return new { id, name, assignedVia, lastDelivered = d?.DeliveredAt, status };
            }

            // Data packages: enrollment-eligible and connection-eligible sets,
            // RBAC-scoped like the real push path (DeviceProfileEndpoints).
            var allDps = await dataPackages.ListAsync(ct);
            var dpEnroll = DeviceProfileEndpoints.SelectDataPackages(allDps, d => d.InstallOnEnrollment, cutoff: null, groups).Select(d => d.Id).ToHashSet();
            var dpConn = DeviceProfileEndpoints.SelectDataPackages(allDps, d => d.InstallOnConnection, cutoff: null, groups).Select(d => d.Id).ToHashSet();
            var dataPackageRows = allDps
                .Where(d => dpEnroll.Contains(d.Id) || dpConn.Contains(d.Id))
                .Select(d => Row(d.Id, d.Name, "datapackage", d.Hash, dpEnroll.Contains(d.Id), dpConn.Contains(d.Id)))
                .ToList();

            // APKs: no RBAC scope, just the install flags.
            var allApks = UpdateServerEndpoints.PackageRepository(options).List();
            var apkRows = allApks
                .Where(a => a.InstallOnEnrollment || a.InstallOnConnection)
                .Select(a => Row(a.Id, a.Name, "apk", DeviceProfileEndpoints.ApkVersion(a), a.InstallOnEnrollment, a.InstallOnConnection))
                .ToList();

            // Device-profile preference entries targeting this device/its groups.
            var profileRepo = new JsonFileRepository<DeviceProfile>(Path.Combine(options.DataDir, "profiles", "profiles.json"));
            var activeProfiles = profileRepo.List().Where(p => p.Active).ToList();
            var profEnroll = DeviceProfileEndpoints.SelectProfiles(activeProfiles.Where(p => p.Enrollment && p.EudUid is null), groups, clientUid: null)
                .Select(p => p.Id).ToHashSet();
            var profConn = DeviceProfileEndpoints.SelectProfiles(activeProfiles.Where(p => p.Connection), groups, uid)
                .Select(p => p.Id).ToHashSet();
            var profileRows = activeProfiles
                .Where(p => profEnroll.Contains(p.Id) || profConn.Contains(p.Id))
                .Select(p => Row(p.Id, p.PreferenceKey, "profile", p.PublishTime.ToString("O"), profEnroll.Contains(p.Id), profConn.Contains(p.Id)))
                .ToList();

            // Map sources ride along at enrollment only, before the device has a
            // known UID — there's nothing to key a receipt on, so these are
            // always "not-tracked" (assigned, delivery unknown).
            var mapRows = options.Enrollment.DeployMapSources
                ? MapSourceEndpoints.Repository(options).List()
                    .Where(m => m.InstallOnEnrollment)
                    .Select(m => Row(m.Id, m.Name, "mapsource", version: null, viaEnrollment: true, viaConnection: false, tracked: false))
                    .ToList()
                : [];

            var cert = (await certs.ListAsync(ct))
                .Where(c => c.EudUid == uid || (username is not null && c.Username == username))
                .OrderByDescending(c => c.IssuedAt)
                .FirstOrDefault();

            var (publish, receive, overlay) = await MartiEndpoints.LoadChannelGrantsAsync(
                username, uid, userChannels, deviceMutes, groupMembers, groupChannels, ct);
            var channelRows = publish.Keys.Concat(receive.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .Select(name =>
                {
                    overlay.TryGetValue(name, out var mute);
                    return new
                    {
                        channel = name,
                        canOut = publish.TryGetValue(name, out var p) && p.Active,
                        canIn = receive.TryGetValue(name, out var r) && r.Active,
                        mutedIn = mute.In,
                        mutedOut = mute.Out,
                    };
                })
                .ToList();

            return Results.Ok(new
            {
                uid,
                username,
                callsign = eud?.Callsign,
                device = eud?.Device,
                os = eud?.Os,
                platform = eud?.Platform,
                teamName = eud?.TeamName,
                lastSeen = eud?.LastSeen,
                cert = cert is null ? null : new
                {
                    commonName = cert.CommonName,
                    serialNumber = cert.SerialNumber,
                    issuedAt = cert.IssuedAt,
                    notAfter = cert.NotAfter,
                    revoked = cert.Revoked,
                    revokedAt = cert.RevokedAt,
                },
                dataPackages = dataPackageRows,
                apks = apkRows,
                profiles = profileRows,
                mapSources = mapRows,
                channels = channelRows,
            });
        });
    }
}
