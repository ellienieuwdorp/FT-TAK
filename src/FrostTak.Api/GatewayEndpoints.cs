using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using FrostTak.Api.Events;
using FrostTak.Api.Hubs;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;
using FrostTak.Api.HostedServices;
using FrostTak.Api.Security;
using FrostTak.Domain.Gateways;
using FrostTak.Domain.Meshtastic;
using FrostTak.Domain.Identity;
using MeshtasticChannel = FrostTak.Domain.Meshtastic.MeshtasticChannel;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// Management + telemetry REST for CoT Gateways (camelCase JSON). Administrators
/// create/update/delete gateways; each gateway authenticates its telemetry with
/// a dedicated <c>ftk_</c> API key minted under an OPERATOR-role user (so a
/// leaked gateway key cannot reach admin-write routes). A public, token-gated
/// <c>install.sh</c> serves a one-shot installer with the real key baked in.
/// </summary>
public static class GatewayEndpoints
{
    // Presence windows mirror the EUD idea: a live heartbeat is "online"; a
    // same-day one is "degraded"; older is "offline"; never-seen is "unknown".
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StaleWindow = TimeSpan.FromHours(24);

    // A crashed inbound request can leave its deterministic audit row in
    // "processing". Reclaim only after this grace period so a slow-but-live
    // bridge is never duplicated, while a genuinely interrupted one retries.
    private static readonly TimeSpan InboundProcessingRetry = TimeSpan.FromMinutes(2);

    public static void MapGatewayEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // --- ADMIN (administrator role, checked in-handler like ApiKeyEndpoints) ---

        api.MapGet("/gateways", async (
            HttpContext ctx, IAdminStore<Gateway> store, IAdminStore<GatewayChatQueueItem> queue,
            ISystemClock clock, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var now = clock.UtcNow;
            var all = await store.ListAsync(ct);
            var backlog = (await queue.ListAsync(ct))
                .Where(i => i.Status == GatewayChatQueueStatus.Pending)
                .GroupBy(i => i.GatewayId)
                .ToDictionary(g => g.Key, g => g.Count());
            return Results.Ok(all.OrderBy(g => g.Name)
                .Select(g => Dto(g, now, backlog.GetValueOrDefault(g.Id))));
        });

        // Mesh-extension health: per-gateway relay/delivery counters plus fleet
        // totals, so the admin view can answer "is the tower network healthy?"
        // without opening every gateway's queue/log. 24h window for traffic;
        // queue counts are the current durable rows (pending is the backlog).
        api.MapGet("/gateways/fleet-health", async (
            HttpContext ctx, IAdminStore<Gateway> store, IAdminStore<GatewayChatQueueItem> queue,
            IAdminStore<GatewayMessageLog> log, IAdminStore<MeshtasticNode> nodes,
            ISystemClock clock, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var now = clock.UtcNow;
            var since = now - TimeSpan.FromHours(24);
            var all = await store.ListAsync(ct);
            var queueBy = (await queue.ListAsync(ct)).ToLookup(i => i.GatewayId);
            var logsBy = (await log.ListAsync(ct))
                .Where(m => m.CreatedAt >= since)
                .ToLookup(m => m.GatewayId);
            var nodesHeard = (await nodes.ListAsync(ct))
                .GroupBy(n => n.SourceGatewayId)
                .ToDictionary(g => g.Key, g => g.Count());

            var rows = all.OrderBy(g => g.Name).Select(g =>
            {
                var q = queueBy[g.Id].ToList();
                var lg = logsBy[g.Id].ToList();
                var status = ParseJson(g.StatusJson);
                return new
                {
                    id = g.Id,
                    name = g.Name,
                    role = GatewayRole.Normalize(g.Role),
                    health = Health(g, now),
                    lastHeartbeat = g.LastHeartbeat,
                    heartbeatAgeSeconds = g.LastHeartbeat is { } hb
                        ? (int)Math.Max(0, (now - hb).TotalSeconds)
                        : (int?)null,
                    version = g.Version,
                    targetVersion = g.TargetVersion,
                    enabled = g.Enabled,
                    connection = StatusString(status, "connection"),
                    connected = StatusBool(status, "connected"),
                    lastError = StatusString(status, "lastError"),
                    update = StatusString(status, "update"),
                    radioNodes = StatusInt(status, "nodes"),
                    channels = status?["channels"] is JsonArray ch ? ch.Count : 0,
                    nodesHeard = nodesHeard.GetValueOrDefault(g.Id),
                    chatBacklog = q.Count(i => i.Status == GatewayChatQueueStatus.Pending),
                    pending = q.Count(i => i.Status == GatewayChatQueueStatus.Pending),
                    delivered = q.Count(i => i.Status == GatewayChatQueueStatus.Delivered),
                    acked = q.Count(i => i.Status == GatewayChatQueueStatus.Acked),
                    failed = q.Count(i => i.Status == GatewayChatQueueStatus.Failed),
                    inbound24h = lg.Count(m => m.Direction == GatewayMessageDirection.Inbound),
                    outbound24h = lg.Count(m => m.Direction == GatewayMessageDirection.Outbound),
                    echoes24h = lg.Count(m => m.Outcome == GatewayMessageOutcome.Echo),
                    lastInboundAt = lg.Where(m => m.Direction == GatewayMessageDirection.Inbound)
                        .Select(m => (DateTimeOffset?)m.CreatedAt).Max(),
                    lastOutboundAt = lg.Where(m => m.Direction == GatewayMessageDirection.Outbound)
                        .Select(m => (DateTimeOffset?)m.CreatedAt).Max(),
                };
            }).ToList();

            var acked = rows.Sum(r => r.acked);
            var failed = rows.Sum(r => r.failed);
            var totals = new
            {
                gateways = rows.Count,
                online = rows.Count(r => r.health == "online"),
                degraded = rows.Count(r => r.health == "degraded"),
                offline = rows.Count(r => r.health == "offline"),
                unknown = rows.Count(r => r.health == "unknown"),
                towers = rows.Count(r => r.role == GatewayRole.Tower),
                towersOnline = rows.Count(r => r.role == GatewayRole.Tower && r.health == "online"),
                nodesHeard = nodesHeard.Values.Sum(),
                pending = rows.Sum(r => r.pending),
                acked,
                failed,
                deliverySuccessPct = acked + failed > 0
                    ? Math.Round(100.0 * acked / (acked + failed), 1)
                    : (double?)null,
                inbound24h = rows.Sum(r => r.inbound24h),
                outbound24h = rows.Sum(r => r.outbound24h),
                echoes24h = rows.Sum(r => r.echoes24h),
            };

            return Results.Ok(new { generatedAt = now, totals, gateways = rows });
        });

        api.MapPost("/gateways", async (
            CreateGatewayRequest req, HttpContext ctx, IAdminStore<Gateway> store, IAdminStore<ApiKey> apiKeys,
            IAdminStore<User> users, ISystemClock clock, AuditLog audit, FtTakOptions options, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var type = string.IsNullOrWhiteSpace(req.Type) ? "meshtastic" : req.Type.Trim();

            // Mint the gateway's key under an OPERATOR user so a leaked key can
            // never hit an admin-write route. Fall back to the creating admin
            // only if the deployment has no operator account (noted in docs).
            var owner = (await users.ListAsync(ct))
                .FirstOrDefault(u => u.Enabled && string.Equals(u.Role, "operator", StringComparison.OrdinalIgnoreCase));
            owner ??= await users.GetAsync(caller.UserId, ct);
            if (owner is null)
            {
                return Results.BadRequest(new { error = "no owner user available for the gateway key" });
            }

            var plain = ApiKeyAuth.GenerateKey();
            var apiKeyRecord = new ApiKey
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = $"gateway: {req.Name.Trim()}",
                Prefix = plain[..ApiKeyAuth.DisplayPrefixLength],
                KeyHash = ApiKeyAuth.Hash(plain),
                UserId = owner.Id,
                Username = owner.Username,
                CreatedAt = clock.UtcNow,
            };
            await apiKeys.AddAsync(apiKeyRecord, ct);

            var gateway = new Gateway
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = req.Name.Trim(),
                Type = type,
                Role = GatewayRole.Normalize(req.Role),
                ApiKeyId = apiKeyRecord.Id,
                ApiKeyPlain = plain,
                ConfigJson = req.Config is { } cfg ? cfg.GetRawText() : Gateway.DefaultConfigJson(type),
                Enabled = true,
                InstallToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
                CreatedAt = clock.UtcNow,
                CreatedBy = caller.Username,
            };
            await store.AddAsync(gateway, ct);

            audit.Record(caller.Username, "GATEWAY_CREATE", gateway.Name,
                $"{gateway.Type} gateway {gateway.Id} (key {apiKeyRecord.Prefix}…) owned by {owner.Username}",
                Security.ClientIp.From(ctx), "web");

            var baseUrl = BaseUrl(ctx, options);
            return Results.Ok(new
            {
                gateway = Dto(gateway, clock.UtcNow),
                apiKey = plain, // shown exactly once
                installCommand =
                    $"curl -fsSL \"{baseUrl}/api/gateways/{gateway.Id}/install.sh?token={gateway.InstallToken}\" | sudo sh",
            });
        });

        api.MapPut("/gateways/{id}", async (
            string id, UpdateGatewayRequest req, HttpContext ctx, IAdminStore<Gateway> store,
            IHubContext<CotHub> hub, ISystemClock clock, AuditLog audit,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                gateway.Name = req.Name.Trim();
            }

            if (req.Config is { } cfg)
            {
                gateway.ConfigJson = cfg.GetRawText();
            }

            if (req.Enabled is { } enabled)
            {
                gateway.Enabled = enabled;
            }

            if (req.TargetVersion is not null)
            {
                gateway.TargetVersion = req.TargetVersion.Trim();
            }

            if (req.Role is not null)
            {
                gateway.Role = GatewayRole.Normalize(req.Role);
            }

            await store.UpdateAsync(gateway, ct);
            audit.Record(caller.Username, "GATEWAY_UPDATE", gateway.Name,
                $"gateway {gateway.Id}", Security.ClientIp.From(ctx), "web");
            Push(hub, gateway, clock.UtcNow);
            await PublishMarkerAsync(ingest, gateway, clock.UtcNow, ct);
            return Results.Ok(Dto(gateway, clock.UtcNow));
        });

        api.MapDelete("/gateways/{id}", async (
            string id, HttpContext ctx, IAdminStore<Gateway> store, IAdminStore<ApiKey> apiKeys,
            IHubContext<CotHub> hub, ISystemClock clock, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            // Revoke the gateway's credential alongside the record so a deleted
            // gateway's key can never authenticate again.
            await apiKeys.DeleteAsync(gateway.ApiKeyId, ct);
            await store.DeleteAsync(id, ct);

            audit.Record(caller.Username, "GATEWAY_DELETE", gateway.Name,
                $"gateway {gateway.Id}", Security.ClientIp.From(ctx), "web");
            Push(hub, gateway, clock.UtcNow);
            return Results.NoContent();
        });

        // Available releases + global auto-update state, for the admin version
        // picker. GET is gated to administrators in-handler.
        api.MapGet("/gateways/releases", async (
            HttpContext ctx, GatewayReleaseService releases, JsonFileRepository<GatewaySettings> settings,
            CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            return Results.Ok(await ReleasesResponse(releases, settings, ct));
        });

        // Bypass the 10-minute release cache and refetch from GitHub immediately —
        // e.g. right after publishing a new ft-cot-gateway tag, so it shows up in
        // the version picker without waiting for the cache to expire.
        api.MapPost("/gateways/releases/scan", async (
            HttpContext ctx, GatewayReleaseService releases, JsonFileRepository<GatewaySettings> settings,
            CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            releases.Invalidate();
            return Results.Ok(await ReleasesResponse(releases, settings, ct));
        });

        // Toggle the fleet-wide "track latest" setting (admin-write enforced).
        api.MapPut("/gateways/settings", async (
            GatewaySettingsRequest req, HttpContext ctx, JsonFileRepository<GatewaySettings> settings,
            AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var current = settings.List().FirstOrDefault() ?? new GatewaySettings();
            current.AutoUpdate = req.AutoUpdate;
            if (req.Defaults is { } d)
            {
                current.DefaultChatEnabled = d.ChatEnabled;
                current.DefaultMeshChannels = d.MeshChannels;
                current.DefaultCallsignPrefix = Trimmed(d.CallsignPrefix);
                current.DefaultCotType = Trimmed(d.CotType);
                current.DefaultGroupName = Trimmed(d.GroupName);
                current.DefaultGroupRole = Trimmed(d.GroupRole);
                current.DefaultStaleSeconds = d.StaleSeconds;
                current.DefaultHeartbeatSeconds = d.HeartbeatSeconds;
                current.DefaultConfigPollSeconds = d.ConfigPollSeconds;
                current.DefaultDebug = d.Debug;
            }

            if (!settings.Update(s => s.Id == GatewaySettings.SingletonId, _ => current))
            {
                settings.Add(current);
            }

            audit.Record(caller.Username, "GATEWAY_SETTINGS", "autoUpdate",
                req.AutoUpdate ? "on" : "off", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { autoUpdate = current.AutoUpdate, defaults = DefaultsDto(current) });
        });

        // Pin a target version (default "latest") on all gateways, or just the
        // given ids. The daemons self-update on their next config poll.
        api.MapPost("/gateways/upgrade", async (
            UpgradeRequest req, HttpContext ctx, IAdminStore<Gateway> store, GatewayReleaseService releases,
            IHubContext<CotHub> hub, ISystemClock clock, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var version = string.IsNullOrWhiteSpace(req.Version) ? "latest" : req.Version.Trim();

            // "Upgrade [all] to latest" is a ONE-TIME bump: resolve latest to a
            // concrete tag now and pin THAT, so a click doesn't silently enrol the
            // gateway in perpetual latest-tracking (that's the global auto-update
            // toggle, or a per-gateway "latest" pin set under Configure).
            if (version.Equals("latest", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = await releases.ResolveLatestAsync(ct);
                if (string.IsNullOrWhiteSpace(resolved))
                {
                    return Results.BadRequest(new { error = "could not resolve the latest release (GitHub unreachable)" });
                }

                version = resolved;
            }
            else if (!IsValidTag(version))
            {
                return Results.BadRequest(new { error = "invalid version tag" });
            }

            var all = await store.ListAsync(ct);
            var targets = req.Ids is { Length: > 0 }
                ? all.Where(g => req.Ids.Contains(g.Id)).ToList()
                : all.ToList();

            foreach (var g in targets)
            {
                g.TargetVersion = version;
                await store.UpdateAsync(g, ct);
                Push(hub, g, clock.UtcNow);
            }

            audit.Record(caller.Username, "GATEWAY_UPGRADE", version,
                $"{targets.Count} gateway(s) → {version}", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { updated = targets.Count, version });
        });

        // Re-reveal the one-shot install command + API key for an EXISTING
        // gateway (same id, key, and config) so a host can be re-provisioned
        // without creating a new gateway. The key is shown again deliberately
        // (admin-only, audited), mirroring the create flow.
        api.MapPost("/gateways/{id}/reinstall", async (
            string id, HttpContext ctx, IAdminStore<Gateway> store, FtTakOptions options,
            AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            audit.Record(caller.Username, "GATEWAY_REINSTALL", gateway.Name,
                $"re-revealed install for gateway {gateway.Id}", Security.ClientIp.From(ctx), "web");

            var baseUrl = BaseUrl(ctx, options);
            return Results.Ok(new
            {
                name = gateway.Name,
                apiKey = gateway.ApiKeyPlain,
                installCommand =
                    $"curl -fsSL \"{baseUrl}/api/gateways/{gateway.Id}/install.sh?token={gateway.InstallToken}\" | sudo sh",
            });
        });

        // One-shot: ask this gateway to reconnect and re-run its handshake on
        // its next config poll, re-capturing channels/PSKs and the raw radio
        // config for the admin UI. Served (and cleared) by GET /gateways/config.
        api.MapPost("/gateways/{id}/refresh", async (
            string id, HttpContext ctx, IAdminStore<Gateway> store, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            gateway.RefreshRequested = true;
            await store.UpdateAsync(gateway, ct);
            audit.Record(caller.Username, "GATEWAY_REFRESH", gateway.Name,
                "requested a fresh channel/radio-config dump", Security.ClientIp.From(ctx), "web");
            return Results.NoContent();
        });

        // One-shot: restart just the daemon process on its next config poll
        // (systemd relaunches it — no elevated privilege needed).
        api.MapPost("/gateways/{id}/restart-service", async (
            string id, HttpContext ctx, IAdminStore<Gateway> store, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            gateway.ServiceRestartRequested = true;
            await store.UpdateAsync(gateway, ct);
            audit.Record(caller.Username, "GATEWAY_RESTART_SERVICE", gateway.Name,
                "requested a daemon restart", Security.ClientIp.From(ctx), "web");
            return Results.NoContent();
        });

        // One-shot: reboot the whole host on its next config poll. Only takes
        // effect on daemons reinstalled after the privileged reboot-watcher
        // sibling unit shipped — see deploy/install.sh.
        api.MapPost("/gateways/{id}/restart-host", async (
            string id, HttpContext ctx, IAdminStore<Gateway> store, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null || !IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            gateway.HostRestartRequested = true;
            await store.UpdateAsync(gateway, ct);
            audit.Record(caller.Username, "GATEWAY_RESTART_HOST", gateway.Name,
                "requested a host reboot", Security.ClientIp.From(ctx), "web");
            return Results.NoContent();
        });

        // --- GATEWAY-FACING (API-key auth; exempt from admin-write enforcement) ---

        api.MapPost("/gateways/register", async (
            GatewayRegisterRequest req, HttpContext ctx, IAdminStore<Gateway> store,
            IHubContext<CotHub> hub, ISystemClock clock, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            gateway.Version = string.IsNullOrWhiteSpace(req.Version) ? gateway.Version : req.Version.Trim();
            gateway.LastHeartbeat = clock.UtcNow;
            gateway.LastIp = Security.ClientIp.From(ctx);
            gateway.StatusJson = JsonSerializer.Serialize(new
            {
                host = req.Host,
                type = req.Type,
                registeredAt = clock.UtcNow,
            });
            await store.UpdateAsync(gateway, ct);

            Push(hub, gateway, clock.UtcNow);
            return Results.Ok(new { ok = true, config = ParseJson(gateway.ConfigJson) });
        });

        api.MapPost("/gateways/heartbeat", async (
            GatewayHeartbeatRequest req, HttpContext ctx, IAdminStore<Gateway> store,
            IAdminStore<MeshtasticChannel> meshChannels,
            IHubContext<CotHub> hub, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            gateway.LastHeartbeat = clock.UtcNow;
            gateway.LastIp = Security.ClientIp.From(ctx);
            if (!string.IsNullOrWhiteSpace(req.Version))
            {
                gateway.Version = req.Version.Trim();
            }

            if (req.Detail is { } detail)
            {
                gateway.StatusJson = detail.GetRawText();
                await SyncLearnedChannelsAsync(gateway, detail, meshChannels, ct);
            }
            else if (!string.IsNullOrWhiteSpace(req.Status))
            {
                gateway.StatusJson = JsonSerializer.Serialize(new { status = req.Status });
            }

            await store.UpdateAsync(gateway, ct);
            Push(hub, gateway, clock.UtcNow);
            await PublishMarkerAsync(ingest, gateway, clock.UtcNow, ct); // flip grey→green promptly
            return Results.Ok(new { ok = true, config = ParseJson(gateway.ConfigJson) });
        });

        // Daemon log push → per-gateway rolling log for the admin viewer. Authed
        // by the gateway's own API key (ResolveGateway scopes it to that gateway);
        // body is plain text appended to {DataDir}/gateways/logs/{id}.log.
        api.MapPost("/gateways/logs", async (
            HttpContext ctx, IAdminStore<Gateway> store, FtTakOptions options, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            using var reader = new StreamReader(ctx.Request.Body);
            var text = await reader.ReadToEndAsync(ct);
            GatewayLogStore.Append(options, gateway.Id, text);
            return Results.Ok();
        });

        // Admin tail of a gateway's streamed log (same shape as the Map Studio
        // build log) — drives the roster's right-click "Logs" live viewer.
        api.MapGet("/gateways/{id}/logs", (string id, HttpContext ctx, FtTakOptions options) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var (log, exists, bytes, truncated) = GatewayLogStore.ReadTail(options, id);
            return Results.Ok(new { id, exists, log, bytes, truncated });
        });

        api.MapGet("/gateways/config", async (
            HttpContext ctx, IAdminStore<Gateway> store, GatewayReleaseService releases,
            JsonFileRepository<GatewaySettings> settings, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            var update = await ResolveUpdateAsync(ctx, gateway, releases, settings, ct);
            var gs = settings.List().FirstOrDefault() ?? new GatewaySettings();

            var refresh = gateway.RefreshRequested;
            var restartService = gateway.ServiceRestartRequested;
            var restartHost = gateway.HostRestartRequested;
            if (refresh || restartService || restartHost)
            {
                gateway.RefreshRequested = false; // fire once, each independently
                gateway.ServiceRestartRequested = false;
                gateway.HostRestartRequested = false;
                await store.UpdateAsync(gateway, ct);
            }

            return Results.Ok(new
            {
                config = ResolveMeshConfig(gateway, gs),
                update,
                refresh,
                restartService,
                restartHost,
            });
        });

        // Chat relayed FrostTak -> mesh: this gateway's PENDING queue items
        // (see GatewayChatRelayService, which enqueues one row per eligible
        // gateway whenever a GeoChat CoT is ingested). A read, not a dequeue —
        // items stay pending until the daemon explicitly acks them below, so a
        // crashed/disconnected daemon just redelivers them on its next poll
        // instead of silently losing them (the old design's in-memory "since"
        // cursor reset to "now" on every daemon restart).
        api.MapGet("/gateways/chat", async (
            HttpContext ctx, IAdminStore<Gateway> store, IAdminStore<GatewayChatQueueItem> queue,
            CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            var pending = (await queue.ListAsync(ct))
                .Where(i => i.GatewayId == gateway.Id && i.Status == GatewayChatQueueStatus.Pending)
                .OrderBy(i => i.EnqueuedAt)
                .Take(50)
                .ToList();

            foreach (var item in pending)
            {
                item.Attempts++;
                await queue.UpdateAsync(item, ct);
            }

            return Results.Ok(pending.Select(i => new
            {
                id = i.Id, senderCallsign = i.SenderCallsign, text = i.Text, sentAt = i.SentAt,
                index = i.Index, channel = i.Channel,
            }));
        });

        // Inbound mesh chat report: the daemon forwards EVERY text frame its
        // radio hears (bridged or not) so bridging policy, channel scoping, and
        // auditing all live here, not spread across daemons. The server decides
        // whether to bridge based on the gateway's channel bindings, scopes the
        // resulting CoT to that FrostTak channel (RBAC fan-out then reaches
        // exactly the users + gateways that share it), and records the outcome —
        // including WHY a message was dropped — so nothing is ever silently lost.
        api.MapPost("/gateways/inbound", async (
            GatewayInboundRequest req, HttpContext ctx, IAdminStore<Gateway> store,
            JsonFileRepository<GatewaySettings> settings, IAdminStore<GatewayMessageLog> log,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, GatewayAccess access,
            GatewayRelayEchoCache echoes, MeshtasticNodeLearner nodes,
            ILogger<MeshtasticNodeLearner> nodeLog, ISystemClock clock,
            CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            // Central Meshtastic node DB: learn from any gateway's mesh traffic.
            // Node upkeep is auxiliary — a failure here must never drop the chat
            // report itself, so log it and carry on (the next report retries).
            var messageType0 = NormalizeMessageType(req.MessageType);
            try
            {
                await nodes.LearnAsync(gateway.Id, nodeIdOrNull(req.NodeId), req.NodeNum,
                    longName: messageType0 == GatewayMessageType.NodeInfo ? req.Text : null,
                    shortName: req.ShortName, hwModel: req.HwModel, role: req.Role, publicKey: req.PublicKey,
                    lat: req.HasPos ? req.Lat : null, lon: req.HasPos ? req.Lon : null, alt: req.Alt,
                    battery: req.Battery, snr: (float?)req.Snr, rssi: req.Rssi, ct: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                nodeLog.LogWarning(ex, "Node learn failed for {Node} reported by gateway {Gateway}",
                    req.NodeId ?? req.NodeNum ?? "?", gateway.Id);
            }

            var gs = settings.List().FirstOrDefault() ?? new GatewaySettings();
            var config = ResolveMeshConfig(gateway, gs);
            var chatEnabled = config["chatEnabled"]?.GetValue<bool>() ?? true;
            var prefix = config["callsignPrefix"]?.GetValue<string>() ?? "MESH-";
            var bindings = ResolveMeshChannels(gateway, gs);
            // Resolve by the local index the daemon reported. A frame the RADIO
            // could not decrypt has no local index (-1): the daemon only knows
            // the Meshtastic channel NAME from the server key that opened it.
            // Ask this gateway's last reported radio channel list which local
            // index carries that name, then bind that index. (Fall back to a
            // binding whose FrostTak channel name matches, for configs that use
            // the same name on both sides.)
            var binding = bindings.FirstOrDefault(b => b.Index == req.Index);
            if (binding is null && !string.IsNullOrWhiteSpace(req.Channel))
            {
                binding = bindings.FirstOrDefault(b => string.Equals(
                    b.Channel, req.Channel, StringComparison.OrdinalIgnoreCase));
                if (binding is null && RadioChannelIndex(gateway, req.Channel) is { } radioIndex)
                {
                    binding = bindings.FirstOrDefault(b => b.Index == radioIndex);
                }
            }

            var messageType = messageType0;
            var nodeId = string.IsNullOrWhiteSpace(req.NodeId) ? "unknown" : req.NodeId.Trim();
            var shortName = string.IsNullOrWhiteSpace(req.ShortName) ? nodeId : req.ShortName!.Trim();
            var text = (req.Text ?? "").Trim();
            var detail = $"SNR {req.Snr:0.0} RSSI {req.Rssi} hops {req.Hops}";
            var packetId = (req.PacketId ?? "").Trim();
            // Older daemons (before MeshPacket.id field 6 was parsed) report
            // "0" for every frame. Treating that as an idempotency key would
            // make the server discard every message after the first from a
            // node as a "duplicate"; a generated id keeps them flowing and
            // simply loses retransmit dedupe for that legacy daemon.
            var idempotencyKey = packetId.Length > 0 && packetId != "0" ? packetId : null;
            var logId = idempotencyKey is null
                ? Guid.NewGuid().ToString("N")
                : $"in:{gateway.Id}:{messageType}:{nodeId}:{idempotencyKey}";
            var channel = binding?.Channel ?? req.Channel ?? "";

            if (messageType == GatewayMessageType.Chat && text.Length == 0)
            {
                return Results.BadRequest(new { error = "text is required" });
            }

            // The packet id is the daemon's idempotency key. Claim the durable
            // audit row BEFORE bridging: a retransmitted mesh packet (or a
            // concurrent duplicate report) must not create a second CoT and a
            // second outbound relay. The row doubles as the audit entry and is
            // advanced in place below. A crashed claimant can be retried after
            // InboundProcessingRetry; a live/terminal one is returned as-is.
            var row = GatewayAudit.Row(clock, logId, gateway.Id,
                GatewayMessageDirection.Inbound, req.Index, channel, nodeId, text,
                cotUid: req.CotUid, bridged: req.Bridged,
                outcome: GatewayMessageOutcome.Processing, detail: null,
                messageType, packetId, req.OutChannels ?? "");
            if (!await log.TryAddAsync(row, ct))
            {
                var existing = await log.GetAsync(logId, ct);
                if (existing is { Outcome: GatewayMessageOutcome.Processing }
                    && clock.UtcNow - existing.UpdatedAt > InboundProcessingRetry)
                {
                    existing.UpdatedAt = clock.UtcNow;
                    await log.UpdateAsync(existing, ct);
                    row = existing;
                }
                else
                {
                    return Results.Ok(new
                    {
                        bridged = existing?.Bridged ?? false,
                        outcome = existing?.Outcome ?? "duplicate",
                        cotUid = existing?.CotUid,
                    });
                }
            }

            // ---- AUDIT-ONLY: track a mesh message that is NOT bridged. ----
            // Every meshtastic message in/out is recorded even when nothing
            // crosses the bridge; "not-bridged"/"dropped:*" say why.
            if (req.AuditOnly)
            {
                var outcome = string.IsNullOrWhiteSpace(req.Outcome)
                    ? (req.Bridged ? GatewayMessageOutcome.Bridged : GatewayMessageOutcome.NotBridged)
                    : req.Outcome!;
                var auditDetail = string.IsNullOrWhiteSpace(req.Detail) ? detail : $"{detail} · {req.Detail}";
                row.CotUid = req.CotUid;
                row.Bridged = req.Bridged;
                row.Outcome = outcome;
                row.Detail = auditDetail;
                row.UpdatedAt = clock.UtcNow;
                await log.UpdateAsync(row, ct);
                return Results.Ok(new { bridged = req.Bridged, outcome });
            }

            // ---- CHAT (GeoChat) bridging path. ----
            if (messageType == GatewayMessageType.Chat)
            {
                // Decide (and record) the disposition. A dropped message is still
                // logged — the whole point is being able to see WHY it didn't bridge.
                // Standard access control: the gateway must be allowed to PUBLISH
                // on the bound channel (CanOut for gateway:<id>, direct or via a
                // shared group; __ANON__ default when unassigned).
                string? dropReason = !chatEnabled ? GatewayMessageOutcome.DroppedChatDisabled
                    : binding is null ? GatewayMessageOutcome.DroppedNoBinding
                    : !binding.RelayIn ? GatewayMessageOutcome.DroppedRelayOff
                    : !access.CanPublish(gateway, bindings, binding.Channel) ? GatewayMessageOutcome.DroppedNoPublish
                    : null;

                if (dropReason is not null)
                {
                    row.Channel = binding?.Channel ?? "";
                    row.CotUid = null;
                    row.Bridged = false;
                    row.Outcome = dropReason;
                    row.Detail = detail;
                    row.OutChannels = "";
                    row.UpdatedAt = clock.UtcNow;
                    await log.UpdateAsync(row, ct);
                    return Results.Ok(new { bridged = false, outcome = dropReason });
                }

                // A relayed message leaves another gateway's radio as
                // "<callsign>: <text>". If this report is that same text coming
                // back over the air (overlapping coverage), bridging it again
                // would queue it right back onto the mesh — forever. Audit the
                // echo and stop here instead.
                if (echoes.IsEcho(binding!.Channel, text))
                {
                    row.Channel = binding.Channel;
                    row.CotUid = null;
                    row.Bridged = false;
                    row.Outcome = GatewayMessageOutcome.Echo;
                    row.Detail = $"{detail} · echo of a recently relayed message";
                    row.OutChannels = "";
                    row.UpdatedAt = clock.UtcNow;
                    await log.UpdateAsync(row, ct);
                    return Results.Ok(new { bridged = false, outcome = GatewayMessageOutcome.Echo });
                }

                // Bridge it: a channel-scoped GeoChat ingested through the normal
                // path. OutChannels=[the bound channel] makes RBAC fan-out deliver it
                // to exactly the users AND gateways that share that channel/group.
                var senderUid = $"meshtastic-{nodeId}";
                var callsign = prefix + shortName;
                var xml = CotFactory.BuildGatewayGeoChat(
                    senderUid, callsign, text, clock.UtcNow, binding!.Channel,
                    gateway.Id, binding.Channel, req.Lat, req.Lon, req.HasPos);
                var result = await ingest.HandleAsync(
                    new IngestCotCommand(xml, $"gateway:{gateway.Id}", OutChannels: [binding.Channel]), ct);

                var bridged = result.Accepted;
                // Proof of delivery for mesh→ATAK: accepted + published. The
                // event is persisted and fanned out on the bound channel to
                // every principal whose IN reaches it (users + other gateways).
                row.Channel = binding.Channel;
                row.CotUid = result.Event?.Uid;
                row.Bridged = bridged;
                row.Outcome = bridged ? GatewayMessageOutcome.Bridged : GatewayMessageOutcome.Failed;
                row.Detail = bridged ? detail : $"{detail} · ingest rejected: {result.Reason}";
                row.OutChannels = binding.Channel;
                row.UpdatedAt = clock.UtcNow;
                await log.UpdateAsync(row, ct);

                return Results.Ok(new { bridged, outcome = bridged ? "bridged" : "failed", cotUid = result.Event?.Uid });
            }

            // ---- NON-CHAT mesh messages (position/nodeinfo/telemetry/...). ----
            // Not bridged to a mesh relay; recorded for the full in/out audit.
            // (Positions are bridged to ATAK as PLI by the daemon; this row
            // tracks that with a separate audit-only report.)
            row.CotUid = req.CotUid;
            row.Bridged = req.Bridged;
            row.Outcome = string.IsNullOrWhiteSpace(req.Outcome) ? GatewayMessageOutcome.NotBridged : req.Outcome!;
            row.Detail = string.IsNullOrWhiteSpace(req.Detail) ? detail : $"{detail} · {req.Detail}";
            row.OutChannels = req.OutChannels ?? "";
            row.UpdatedAt = clock.UtcNow;
            await log.UpdateAsync(row, ct);
            return Results.Ok(new { bridged = req.Bridged, outcome = GatewayMessageOutcome.NotBridged });
        });

        // Ack: the daemon calls this after it has actually sent each message
        // onto the mesh radio (or skipped it on purpose, e.g. chat disabled).
        // Only a message the daemon confirms leaving the radio is marked
        // delivered — one it couldn't send (radio disconnected) is left
        // pending so it's retried on the next poll instead of dropped.
        api.MapPost("/gateways/chat/ack", async (
            GatewayChatAckRequest req, HttpContext ctx, IAdminStore<Gateway> store,
            IAdminStore<GatewayChatQueueItem> queue, IAdminStore<GatewayMessageLog> log,
            GatewayRelayEchoCache echoes, ISystemClock clock, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            var ids = (req.Ids ?? []).ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0)
            {
                return Results.Ok(new { acked = 0 });
            }

            var all = await queue.ListAsync(ct);
            var acked = 0;
            foreach (var item in all.Where(i => i.GatewayId == gateway.Id && ids.Contains(i.Id)))
            {
                // /ack is the daemon's "bytes left the radio" signal. A radio
                // NAK can race ahead of it (OnDelivery runs on the mesh read
                // loop while chatPollLoop is still finishing its batch), so a
                // late /ack must NEVER downgrade a terminal failed/acked row to
                // delivered. Only the pending -> delivered transition belongs
                // here; stronger evidence is owned by /chat/delivery below.
                if (item.Status != GatewayChatQueueStatus.Pending)
                {
                    continue;
                }

                item.Status = GatewayChatQueueStatus.Delivered;
                item.DeliveredAt = clock.UtcNow;
                await queue.UpdateAsync(item, ct);
                // The bytes are on the air now; start/refresh the echo window
                // from the actual transmission time, not just queue time.
                echoes.RememberSent(item.Channel, item.Text);
                await GatewayAudit.AdvanceAsync(log, clock, item.Id,
                    GatewayMessageOutcome.Delivered, bridged: true, detail: null, ct);
                acked++;
            }

            return Results.Ok(new { acked });
        });

        // Radio-level proof of delivery: the daemon reports the mesh ROUTING-app
        // ACK/NAK for a message it sent. ack=true (routing error NONE) is
        // end-to-end proof it reached the mesh; ack=false carries the firmware's
        // failure reason (e.g. "no route", "max retransmit"). This is the second
        // and strongest delivery signal — distinct from the daemon merely having
        // handed the bytes to the radio (the /ack call above).
        api.MapPost("/gateways/chat/delivery", async (
            GatewayChatDeliveryRequest req, HttpContext ctx, IAdminStore<Gateway> store,
            IAdminStore<GatewayChatQueueItem> queue, IAdminStore<GatewayMessageLog> log,
            ISystemClock clock, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            var results = req.Results ?? [];
            var updated = 0;
            foreach (var r in results)
            {
                if (string.IsNullOrWhiteSpace(r.Id))
                {
                    continue;
                }

                var item = await queue.GetAsync(r.Id, ct);
                if (item is null || item.GatewayId != gateway.Id)
                {
                    continue;
                }

                if (r.Ack)
                {
                    // A routing ACK is the strongest proof and may upgrade any
                    // prior state (including a NAK from an earlier attempt).
                    if (item.Status == GatewayChatQueueStatus.Acked)
                    {
                        continue;
                    }

                    item.Status = GatewayChatQueueStatus.Acked;
                    item.AckedAt = clock.UtcNow;
                    item.FailureReason = null;
                    await GatewayAudit.AdvanceAsync(log, clock, item.Id,
                        GatewayMessageOutcome.Acked, bridged: true, detail: "mesh routing ACK", ct);
                }
                else
                {
                    // Never let a late/duplicate NAK downgrade a confirmed ACK.
                    if (item.Status == GatewayChatQueueStatus.Acked)
                    {
                        continue;
                    }

                    item.Status = GatewayChatQueueStatus.Failed;
                    item.FailureReason = string.IsNullOrWhiteSpace(r.Reason) ? "mesh NAK" : r.Reason!.Trim();
                    await GatewayAudit.AdvanceAsync(log, clock, item.Id,
                        GatewayMessageOutcome.Failed, bridged: false, detail: item.FailureReason, ct);
                }

                await queue.UpdateAsync(item, ct);
                updated++;
            }

            return Results.Ok(new { updated });
        });

        // --- Central Meshtastic node database ---
        // Learned from any gateway's mesh traffic + admin-added; redistributed
        // to the whole fleet so one gateway learning a node benefits all.

        // Admin: full node DB.
        api.MapGet("/gateways/nodes", async (
            HttpContext ctx, MeshtasticNodeLearner nodes, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            return Results.Ok(await nodes.ListAsync(ct));
        });

        // Admin: add/seed a node manually.
        api.MapPost("/gateways/nodes", async (
            MeshtasticNode req, HttpContext ctx, MeshtasticNodeLearner nodes, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            await nodes.LearnAsync(req.SourceGatewayId ?? "", req.Id, req.NodeNum,
                req.LongName, req.ShortName, req.HwModel, req.Role, req.PublicKey,
                req.Lat, req.Lon, req.Alt, req.Battery, req.Snr, req.Rssi, ct);
            return Results.Ok(new { ok = true });
        });

        // Gateway-facing: pull the whole shared node DB for redistribution.
        api.MapGet("/gateways/mesh-nodes", async (
            HttpContext ctx, IAdminStore<Gateway> store, MeshtasticNodeLearner nodes, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(await nodes.ListAsync(ct));
        });

        // Gateway-facing: every Meshtastic channel PSK the server holds, learned
        // from each gateway's handshake or entered by an admin. The daemon tries
        // its own radio channels first and falls back to these keys, so a frame
        // another network encrypted — which this gateway's radio therefore hands
        // up undecoded — can still be decrypted and bridged. Only authenticated
        // gateways see key material; names let the daemon attribute the channel.
        api.MapGet("/gateways/mesh-keys", async (
            HttpContext ctx, IAdminStore<Gateway> store, IAdminStore<MeshtasticChannel> channels,
            JsonFileRepository<GatewaySettings> settings, GatewayAccess access,
            CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            var gs = settings.List().FirstOrDefault() ?? new GatewaySettings();
            var bindings = ResolveMeshChannels(gateway, gs);

            var keys = (await channels.ListAsync(ct))
                .Where(c => !string.IsNullOrWhiteSpace(c.Psk))
                .GroupBy(c => (Name: c.Name.Trim().ToLowerInvariant(), c.Psk))
                .Select(g => new { name = g.First().Name.Trim(), psk = g.First().Psk })
                // Scope key distribution to channels this gateway is actually
                // granted (publish or receive) — without this, any authenticated
                // gateway could decrypt traffic on a channel it was never given
                // access to, bypassing the same GatewayAccess model that governs
                // every other bridging decision.
                .Where(k => access.CanPublish(gateway, bindings, k.name) || access.CanReceive(gateway, bindings, k.name))
                .OrderBy(k => k.name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Results.Ok(new { channels = keys });
        });

        // Fleet-wide: ALL gateways' streamed daemon logs at once. One section per
        // gateway + a combined stream (per-gateway header + log). Admin.
        api.MapGet("/gateways/logs", async (
            HttpContext ctx, IAdminStore<Gateway> store, FtTakOptions options, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateways = await store.ListAsync(ct);
            var names = gateways.ToDictionary(g => g.Id, g => g.Name);
            var dir = Path.Combine(options.DataDir, "gateways", "logs");

            var ids = new List<string>();
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.log"))
                {
                    ids.Add(Path.GetFileNameWithoutExtension(file));
                }
            }

            // every known gateway (even with no log file yet) + any orphan log file
            ids = ids.Union(gateways.Select(g => g.Id)).OrderBy(x => x).ToList();

            var sections = new List<object>();
            var combined = new System.Text.StringBuilder();
            foreach (var id in ids)
            {
                var (log, exists, bytes, truncated) = GatewayLogStore.ReadTail(options, id);
                var name = names.TryGetValue(id, out var n) ? n : id;
                sections.Add(new { id, name, exists, log, bytes, truncated });
                var block = GatewayLogStore.FormatCombined(name, log);
                if (block.Length > 0)
                {
                    combined.Append(block).Append('\n');
                }
            }

            return Results.Ok(new { gateways = sections, combined = combined.ToString() });
        });

        // Fleet-wide: EVERY gateway's universal message audit at once — every
        // mesh message in/out across all nodes, with outcome + delivery proof.
        // ?direction=inbound|outbound, ?messageType=chat|position|nodeinfo|telemetry,
        // ?gatewayId=..., ?limit. Admin.
        api.MapGet("/gateways/messages", async (
            string? direction, string? messageType, string? gatewayId, int? limit, HttpContext ctx,
            IAdminStore<Gateway> store, IAdminStore<GatewayMessageLog> log, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateways = await store.ListAsync(ct);
            var names = gateways.ToDictionary(g => g.Id, g => g.Name);
            var dir = direction?.Trim().ToLowerInvariant();
            var mt = messageType?.Trim().ToLowerInvariant();
            var gid = gatewayId?.Trim();

            var rows = (await log.ListAsync(ct))
                .Where(m => dir is null or "" || string.Equals(m.Direction, dir, StringComparison.Ordinal))
                .Where(m => mt is null or "" || string.Equals(m.MessageType, mt, StringComparison.OrdinalIgnoreCase))
                .Where(m => string.IsNullOrEmpty(gid) || m.GatewayId == gid)
                .OrderByDescending(m => m.CreatedAt)
                .Take(Math.Clamp(limit ?? 500, 1, 2000))
                .Select(m => new
                {
                    id = m.Id,
                    gatewayId = m.GatewayId,
                    gatewayName = names.TryGetValue(m.GatewayId, out var gn) ? gn : m.GatewayId,
                    direction = m.Direction,
                    index = m.Index,
                    channel = m.Channel,
                    sender = m.Sender,
                    text = m.Text,
                    messageType = m.MessageType,
                    packetId = m.PacketId,
                    outChannels = m.OutChannels,
                    cotUid = m.CotUid,
                    bridged = m.Bridged,
                    outcome = m.Outcome,
                    detail = m.Detail,
                    createdAt = m.CreatedAt,
                    updatedAt = m.UpdatedAt,
                });
            return Results.Ok(rows);
        });

        // Fleet-wide: EVERY gateway's durable outbound mesh-chat queue at once
        // (pending + recently delivered) — every queued message across all nodes.
        // ?limit. Admin.
        api.MapGet("/gateways/chat-queue", async (
            int? limit, HttpContext ctx, IAdminStore<Gateway> store,
            IAdminStore<GatewayChatQueueItem> queue, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var gateways = await store.ListAsync(ct);
            var names = gateways.ToDictionary(g => g.Id, g => g.Name);

            var items = (await queue.ListAsync(ct))
                .OrderByDescending(i => i.EnqueuedAt)
                .Take(Math.Clamp(limit ?? 500, 1, 2000))
                .Select(i => new
                {
                    id = i.Id,
                    gatewayId = i.GatewayId,
                    gatewayName = names.TryGetValue(i.GatewayId, out var gn) ? gn : i.GatewayId,
                    senderCallsign = i.SenderCallsign,
                    text = i.Text,
                    channel = i.Channel,
                    index = i.Index,
                    sentAt = i.SentAt,
                    enqueuedAt = i.EnqueuedAt,
                    status = i.Status,
                    deliveredAt = i.DeliveredAt,
                    ackedAt = i.AckedAt,
                    failureReason = i.FailureReason,
                    attempts = i.Attempts,
                });
            return Results.Ok(items);
        });

        // Debug visibility: an admin can see exactly what's queued/delivered
        // for a gateway — the whole point of a durable queue over the old
        // fire-and-forget cursor is being able to answer "did this message
        // actually go out?" instead of guessing.
        api.MapGet("/gateways/{id}/chat-queue", async (
            string id, int? limit, HttpContext ctx, IAdminStore<Gateway> store,
            IAdminStore<GatewayChatQueueItem> queue, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (await store.GetAsync(id, ct) is null)
            {
                return Results.NotFound();
            }

            var items = (await queue.ListAsync(ct))
                .Where(i => i.GatewayId == id)
                .OrderByDescending(i => i.EnqueuedAt)
                .Take(Math.Clamp(limit ?? 100, 1, 500))
                .Select(i => new
                {
                    id = i.Id,
                    senderCallsign = i.SenderCallsign,
                    text = i.Text,
                    channel = i.Channel,
                    index = i.Index,
                    sentAt = i.SentAt,
                    enqueuedAt = i.EnqueuedAt,
                    status = i.Status,
                    deliveredAt = i.DeliveredAt,
                    ackedAt = i.AckedAt,
                    failureReason = i.FailureReason,
                    attempts = i.Attempts,
                });
            return Results.Ok(items);
        });

        // The universal message audit: EVERY mesh chat this gateway saw, in both
        // directions, bridged or dropped, with the outcome and delivery proof —
        // the "see every message in and out and what happened to it" view.
        // Optional ?direction=inbound|outbound and ?limit filter the feed.
        api.MapGet("/gateways/{id}/messages", async (
            string id, string? direction, int? limit, HttpContext ctx,
            IAdminStore<Gateway> store, IAdminStore<GatewayMessageLog> log, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (await store.GetAsync(id, ct) is null)
            {
                return Results.NotFound();
            }

            var dir = direction?.Trim().ToLowerInvariant();
            // Loaded once (not just this gateway's rows) so an inbound row can
            // be correlated to every OTHER gateway's outbound copy of the same
            // message below — the whole point of this endpoint being able to
            // answer "did this actually reach the other gateway's mesh?".
            var all = await log.ListAsync(ct);
            var gatewayNames = (await store.ListAsync(ct)).ToDictionary(g => g.Id, g => g.Name);
            var rows = all
                .Where(m => m.GatewayId == id)
                .Where(m => dir is null or "" || string.Equals(m.Direction, dir, StringComparison.Ordinal))
                .OrderByDescending(m => m.CreatedAt)
                .Take(Math.Clamp(limit ?? 200, 1, 1000))
                .Select(m => new
                {
                    id = m.Id,
                    direction = m.Direction,
                    index = m.Index,
                    channel = m.Channel,
                    sender = m.Sender,
                    text = m.Text,
                    messageType = m.MessageType,
                    packetId = m.PacketId,
                    outChannels = m.OutChannels,
                    cotUid = m.CotUid,
                    bridged = m.Bridged,
                    outcome = m.Outcome,
                    detail = m.Detail,
                    createdAt = m.CreatedAt,
                    updatedAt = m.UpdatedAt,
                    // Cross-gateway delivery proof: for an inbound (mesh->FrostTak)
                    // message, every OTHER gateway's outbound copy of the SAME
                    // message (same CotUid) and what happened to it on THEIR
                    // mesh — so this gateway's own audit shows whether a message
                    // it originated actually reached the rest of the fleet,
                    // not just that FrostTak accepted it. Null for outbound rows
                    // (they already ARE one of these copies).
                    relayedTo = m.Direction == GatewayMessageDirection.Inbound && !string.IsNullOrEmpty(m.CotUid)
                        ? all.Where(o => o.Direction == GatewayMessageDirection.Outbound
                                && o.CotUid == m.CotUid && o.GatewayId != id)
                            .Select(o => new
                            {
                                gatewayId = o.GatewayId,
                                gatewayName = gatewayNames.GetValueOrDefault(o.GatewayId, o.GatewayId),
                                outcome = o.Outcome,
                                updatedAt = o.UpdatedAt,
                            })
                            .ToList()
                        : null,
                });
            return Results.Ok(rows);
        });

        // Kill a single stuck/unwanted queued message — e.g. one that's never
        // going to be deliverable (radio permanently offline, wrong channel)
        // and is just cluttering the backlog.
        api.MapDelete("/gateways/{id}/chat-queue/{itemId}", async (
            string id, string itemId, HttpContext ctx, AuditLog audit,
            IAdminStore<GatewayChatQueueItem> queue, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var item = await queue.GetAsync(itemId, ct);
            if (item is null || item.GatewayId != id)
            {
                return Results.NotFound();
            }

            await queue.DeleteAsync(itemId, ct);
            audit.Record(ctx.Items["username"] as string ?? "admin", "GATEWAY_CHAT_QUEUE_KILL", id,
                $"killed queued message {itemId}", Security.ClientIp.From(ctx), "web");
            return Results.NoContent();
        });

        // Bulk-clear this gateway's entire PENDING backlog (e.g. after fixing
        // a misconfigured channel binding that queued a pile of undeliverable
        // messages) — delivered history is untouched.
        api.MapDelete("/gateways/{id}/chat-queue", async (
            string id, HttpContext ctx, AuditLog audit,
            IAdminStore<GatewayChatQueueItem> queue, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var pending = (await queue.ListAsync(ct))
                .Where(i => i.GatewayId == id && i.Status == GatewayChatQueueStatus.Pending)
                .ToList();
            foreach (var item in pending)
            {
                await queue.DeleteAsync(item.Id, ct);
            }

            audit.Record(ctx.Items["username"] as string ?? "admin", "GATEWAY_CHAT_QUEUE_CLEAR", id,
                $"cleared {pending.Count} pending message(s)", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { cleared = pending.Count });
        });

        // --- PUBLIC (no auth; install-token gated; allowlisted in AuthMiddleware) ---

        api.MapGet("/gateways/{id}/install.sh", async (
            string id, string? token, HttpContext ctx, IAdminStore<Gateway> store, FtTakOptions options, CancellationToken ct) =>
        {
            var gateway = await store.GetAsync(id, ct);
            if (gateway is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrEmpty(token)
                || !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(token),
                    System.Text.Encoding.UTF8.GetBytes(gateway.InstallToken)))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var script = InstallScript(BaseUrl(ctx, options), gateway);
            return Results.Content(script, "text/plain; charset=utf-8");
        });
    }

    // --- helpers ---

    private static AuthToken? Caller(HttpContext ctx) => ctx.Items["AuthToken"] as AuthToken;

    private static bool IsAdmin(HttpContext ctx) =>
        string.Equals(Caller(ctx)?.Role, "administrator", StringComparison.OrdinalIgnoreCase);

    private static IResult Forbidden() =>
        Results.Json(new { error = "administrator role required" }, statusCode: StatusCodes.Status403Forbidden);

    // The public base URL baked into the install command + the installer's
    // config.yaml. nginx terminates TLS and forwards plain http to Kestrel, so
    // ctx.Request.Scheme is "http" even on an https front; baking that would make
    // the daemon POST to http://, eat nginx's 301→https, and — because Go's HTTP
    // client downgrades POST→GET on a 301 — hit the POST-only /register as a GET
    // (HTTP 405). So derive the PUBLIC scheme from X-Forwarded-Proto (set by
    // nginx) first; absent it a configured BaseHostname implies a canonical TLS
    // front (https); otherwise fall back to the raw request scheme (bare/dev).
    private static string BaseUrl(HttpContext ctx, FtTakOptions options)
    {
        var host = !string.IsNullOrWhiteSpace(options.BaseHostname)
            ? options.BaseHostname
            : ctx.Request.Host.Value;
        var forwardedProto = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        var scheme = !string.IsNullOrWhiteSpace(forwardedProto)
            ? forwardedProto.Split(',', 2)[0].Trim()
            : !string.IsNullOrWhiteSpace(options.BaseHostname)
                ? "https"
                : ctx.Request.Scheme;
        return $"{scheme}://{host}";
    }

    /// <summary>
    /// Build the self-update instruction for a polling gateway, or null when it
    /// should stay put. Resolution: an explicit per-gateway pin wins; else a
    /// <c>latest</c> pin OR the global auto-update toggle tracks the newest
    /// release. We only ever return an instruction we can back with a verified
    /// SHA256 for the daemon's arch, and never one matching its running version.
    /// </summary>
    private static async Task<object?> ResolveUpdateAsync(
        HttpContext ctx, Gateway gateway, GatewayReleaseService releases,
        JsonFileRepository<GatewaySettings> settings, CancellationToken ct)
    {
        var arch = (ctx.Request.Headers["X-Gateway-Arch"].FirstOrDefault() ?? "").Trim().ToLowerInvariant();
        if (arch is not ("amd64" or "arm64" or "armv7"))
        {
            return null; // unknown/absent arch → no matching release asset
        }

        // The LIVE reported version (header) beats the stored one, so a freshly
        // installed gateway that hasn't registered yet isn't told to "upgrade"
        // to the version it already runs.
        var current = (ctx.Request.Headers["X-Gateway-Version"].FirstOrDefault() ?? gateway.Version ?? "").Trim();

        var pin = (gateway.TargetVersion ?? "").Trim();
        var auto = settings.List().FirstOrDefault()?.AutoUpdate ?? false;

        // A "hold" pin freezes this gateway — never auto-update, even with the
        // global toggle on. This is the only way to keep a known-good edge node
        // pinned to its current build while the rest of the fleet tracks latest.
        if (pin.Equals("hold", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? target;
        if (pin.Length > 0 && !pin.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            target = pin;
        }
        else if (pin.Equals("latest", StringComparison.OrdinalIgnoreCase) || auto)
        {
            target = await releases.ResolveLatestAsync(ct);
        }
        else
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(target) || !IsValidTag(target)
            || string.Equals(target, current, StringComparison.Ordinal))
        {
            return null;
        }

        var asset = $"ft-cot-gateway-linux-{arch}";
        var sha = await releases.Sha256Async(target, asset, ct);
        if (string.IsNullOrWhiteSpace(sha))
        {
            return null; // no verified checksum → never instruct an update
        }

        return new
        {
            version = target,
            url = $"https://github.com/{GatewayReleaseService.Repo}/releases/download/{target}/{asset}",
            sha256 = sha,
        };
    }

    /// <summary>
    /// THIS is the authoritative fallback — <c>ResolveMeshConfig</c> below
    /// always resolves a concrete <c>meshChannels</c> list before it ever
    /// reaches a gateway, so in normal operation the daemon's own copy
    /// (<c>config.Defaults()</c> in ft-cot-gateway's internal/config/config.go)
    /// is never consulted; it only matters before a gateway has ever
    /// successfully reached FrostTak. The literal below MUST still match that
    /// Go copy exactly (no shared source of truth across the two repos) —
    /// otherwise a brand-new gateway's pre-first-contact behavior silently
    /// differs from its post-contact one.
    /// </summary>
    private static List<MeshChannelBinding> DaemonDefaultMeshChannels() =>
    [
        new() { Index = 0, Channel = "Cyan", RelayIn = true, RelayOut = true },
    ];

    /// <summary>
    /// Prefix tagging a MeshtasticChannel row as learned from THIS gateway's
    /// handshake (never a real meshtastic.org share URL), so it is never
    /// confused with — or overwritten alongside — a channel an admin pasted
    /// in manually on the Meshtastic page.
    /// </summary>
    private const string LearnedUrlPrefix = "gateway-learned://";

    /// <summary>
    /// Learns the OTS Meshtastic channel list from a gateway's reported radio
    /// channels (its heartbeat detail's <c>channels</c> array) — name, PSK,
    /// uplink/downlink only. Deliberately does NOT touch per-channel LoRa
    /// profile fields (region/modem preset/hop limit/tx power): the daemon
    /// only decodes those generically "by field number, not name" today, and
    /// those fields feed every ATAK device's actual radio config, so a wrong
    /// guess there would push bad settings to real hardware. Each row is keyed
    /// to (gateway, channel index) via a synthetic <see cref="LearnedUrlPrefix"/>
    /// URL — never a channel an admin added by hand, which always has a real
    /// <c>https://meshtastic.org/e/#…</c> URL and is never touched here.
    /// </summary>
    private static async Task SyncLearnedChannelsAsync(
        Gateway gateway, JsonElement detail, IAdminStore<MeshtasticChannel> store,
        CancellationToken ct)
    {
        if (!string.Equals(gateway.Type, "meshtastic", StringComparison.OrdinalIgnoreCase)
            || detail.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("channels", out var channels)
            || channels.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var existing = await store.ListAsync(ct);
        var ownPrefix = $"{LearnedUrlPrefix}{gateway.Id}/";
        var seenIndexes = new HashSet<int>();

        foreach (var ch in channels.EnumerateArray())
        {
            if (!ch.TryGetProperty("index", out var indexEl) || indexEl.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            var index = indexEl.GetInt32();
            var role = ch.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String
                ? roleEl.GetString()
                : null;
            if (string.Equals(role, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                continue; // an empty/disabled channel slot isn't a bridgeable channel
            }

            seenIndexes.Add(index);
            var name = ch.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;
            var pskStd = ch.TryGetProperty("psk", out var pskEl) && pskEl.ValueKind == JsonValueKind.String
                ? pskEl.GetString()
                : null;
            // The daemon encodes PSK as standard base64; FrostTak's Meshtastic
            // channel store (and share-URL builder) expects urlsafe-base64 —
            // same alphabet otherwise, so a character swap is the whole fix.
            var psk = string.IsNullOrEmpty(pskStd) ? "" : pskStd.Replace('+', '-').Replace('/', '_');
            var uplink = ch.TryGetProperty("uplinkEnabled", out var upEl) && upEl.ValueKind == JsonValueKind.True;
            var downlink = ch.TryGetProperty("downlinkEnabled", out var downEl) && downEl.ValueKind == JsonValueKind.True;

            var url = $"{ownPrefix}{index}";
            var row = existing.FirstOrDefault(c => string.Equals(c.Url, url, StringComparison.Ordinal));
            if (row is null)
            {
                await store.AddAsync(new MeshtasticChannel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = string.IsNullOrWhiteSpace(name) ? $"ch{index}" : name,
                    Url = url,
                    Psk = psk,
                    UplinkEnabled = uplink,
                    DownlinkEnabled = downlink,
                }, ct);
            }
            else if (!string.Equals(row.Name, name, StringComparison.Ordinal)
                     || !string.Equals(row.Psk, psk, StringComparison.Ordinal)
                     || row.UplinkEnabled != uplink
                     || row.DownlinkEnabled != downlink)
            {
                row.Name = string.IsNullOrWhiteSpace(name) ? $"ch{index}" : name;
                row.Psk = psk;
                row.UplinkEnabled = uplink;
                row.DownlinkEnabled = downlink;
                await store.UpdateAsync(row, ct);
            }
        }

        // A channel slot this gateway no longer reports (disabled/removed on
        // the radio) shouldn't linger in the bridged list forever.
        foreach (var stale in existing.Where(c =>
            c.Url.StartsWith(ownPrefix, StringComparison.Ordinal)
            && !seenIndexes.Contains(int.Parse(c.Url[ownPrefix.Length..]))))
        {
            await store.DeleteAsync(stale.Id, ct);
        }
    }

    private static string? nodeIdOrNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Map a daemon-reported mesh kind to a <see cref="GatewayMessageType"/>.</summary>
    internal static string NormalizeMessageType(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "chat" or "text" => GatewayMessageType.Chat,
        "position" or "pli" => GatewayMessageType.Position,
        "nodeinfo" or "node-info" or "user" => GatewayMessageType.NodeInfo,
        "telemetry" => GatewayMessageType.Telemetry,
        _ => GatewayMessageType.Unknown,
    };

    // Internal (not private): GatewayChatRelayService reuses this to resolve a
    // gateway's effective chatEnabled/meshChannels before enqueueing it a message.
    /// <summary>
    /// Resolves a gateway's effective mesh config for the daemon: any field left
    /// null in its own ConfigJson inherits the fleet-wide default (<paramref
    /// name="settings"/>), which itself falls back to a hardcoded literal — so
    /// the daemon never sees null for these fields. Connection details and
    /// lat/lon are passed through untouched (never inherited).
    /// </summary>
    internal static JsonNode ResolveMeshConfig(Gateway gateway, GatewaySettings settings)
    {
        var node = ParseJson(gateway.ConfigJson) as JsonObject ?? new JsonObject();

        void Inherit(string key, JsonNode? fallback)
        {
            if (node[key] is null && fallback is not null)
            {
                node[key] = fallback;
            }
        }

        Inherit("chatEnabled", JsonValue.Create(settings.DefaultChatEnabled ?? true));
        Inherit("debug", JsonValue.Create(settings.DefaultDebug ?? false));
        // Only a MISSING/null list inherits the fleet default. An explicit empty
        // array is the operator saying "relay nothing on this gateway" and must
        // survive, exactly like the daemon-side config contract. With neither
        // set, fall back to the daemon's own index-0 default so an inbound
        // message it already decoded still has a binding to bridge through.
        if (node["meshChannels"] is null)
        {
            // Serialize with the WEB (camelCase) contract: JsonNode preserves
            // whatever property names the serializer produced, so using the
            // default (PascalCase) options here would leak `Index`/`Channel`
            // into the daemon/UI JSON instead of `index`/`channel`.
            var defaults = settings.DefaultMeshChannels is { Count: > 0 } fleet
                ? fleet
                : DaemonDefaultMeshChannels();
            node["meshChannels"] = JsonSerializer.SerializeToNode(defaults, JsonSerializerOptions.Web);
        }

        Inherit("callsignPrefix", JsonValue.Create(settings.DefaultCallsignPrefix ?? "MESH-"));
        Inherit("cotType", JsonValue.Create(settings.DefaultCotType ?? "a-f-G-U-C"));
        Inherit("groupName", JsonValue.Create(settings.DefaultGroupName ?? "Cyan"));
        Inherit("groupRole", JsonValue.Create(settings.DefaultGroupRole ?? "Team Member"));
        Inherit("staleSeconds", JsonValue.Create(settings.DefaultStaleSeconds ?? 300));
        Inherit("heartbeatSeconds", JsonValue.Create(settings.DefaultHeartbeatSeconds ?? 30));
        Inherit("configPollSeconds", JsonValue.Create(settings.DefaultConfigPollSeconds ?? 60));

        return node;
    }

    /// <summary>
    /// Maps a Meshtastic channel NAME to the local index on this gateway's radio
    /// using its last reported heartbeat detail. Server-key-decrypted frames
    /// carry no local index (the radio never had the channel), only the channel
    /// name; this is how the server learns which local slot the gateway would
    /// have used for that network.
    /// </summary>
    private static int? RadioChannelIndex(Gateway gateway, string? channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName))
        {
            return null;
        }

        var name = channelName.Trim();
        if (ParseJson(gateway.StatusJson) is not JsonObject status
            || status["channels"] is not JsonArray channels)
        {
            return null;
        }

        foreach (var entry in channels.OfType<JsonObject>())
        {
            var entryName = entry["name"]?.GetValue<string>()?.Trim();
            if (!string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry["index"] is JsonValue v && v.TryGetValue<int>(out var index))
            {
                return index;
            }
        }

        return null;
    }

    /// <summary>The channel bindings this gateway effectively has — its own
    /// config if set, else the fleet default. Shared by the relay service and
    /// the chat-queue poll handler so both agree on the same list.</summary>
    internal static List<MeshChannelBinding> ResolveMeshChannels(Gateway gateway, GatewaySettings settings)
    {
        var node = ResolveMeshConfig(gateway, settings)["meshChannels"];
        // ConfigJson is camelCase (the daemon/UI contract), while the domain
        // record is PascalCase. JsonNode.Deserialize without options uses the
        // case-sensitive defaults, which silently turned every relayIn/relayOut
        // flag false and left Channel empty — dropping all bridged chat.
        List<MeshChannelBinding> list;
        try
        {
            list = node?.Deserialize<List<MeshChannelBinding>>(JsonSerializerOptions.Web) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // A hand-edited/legacy config with the wrong shape (e.g. an object
            // keyed by index, or a string index) must not 500 every inbound
            // report. Treat it as "no bindings": messages are then audited as
            // dropped:no-binding, which points straight at the bad config.
            return [];
        }

        // Meshtastic has exactly 8 channels (indices 0-7); drop any out-of-range
        // or duplicate-index rows defensively so nothing routes to a phantom
        // channel slot. Every index 0..7 may independently map to a group.
        return list
            .Where(b => b.Index >= 0 && b.Index <= MeshChannelBinding.MaxIndex
                && !string.IsNullOrWhiteSpace(b.Channel))
            .GroupBy(b => b.Index)
            .Select(g => g.First())
            .OrderBy(b => b.Index)
            .ToList();
    }

    private static object DefaultsDto(GatewaySettings s) => new
    {
        chatEnabled = s.DefaultChatEnabled,
        meshChannels = s.DefaultMeshChannels,
        callsignPrefix = s.DefaultCallsignPrefix,
        cotType = s.DefaultCotType,
        groupName = s.DefaultGroupName,
        groupRole = s.DefaultGroupRole,
        staleSeconds = s.DefaultStaleSeconds,
        heartbeatSeconds = s.DefaultHeartbeatSeconds,
        configPollSeconds = s.DefaultConfigPollSeconds,
        debug = s.DefaultDebug,
    };

    private static async Task<object> ReleasesResponse(
        GatewayReleaseService releases, JsonFileRepository<GatewaySettings> settings, CancellationToken ct)
    {
        var latest = await releases.ResolveLatestAsync(ct);
        var list = await releases.ListReleasesAsync(ct);
        var current = settings.List().FirstOrDefault() ?? new GatewaySettings();
        return new
        {
            latest,
            autoUpdate = current.AutoUpdate,
            defaults = DefaultsDto(current),
            releases = list.Select(r => new
            {
                tag = r.Tag,
                name = r.Name,
                publishedAt = r.PublishedAt,
                prerelease = r.Prerelease,
            }),
        };
    }

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // A conservative release-tag allowlist so a pinned value can't inject path
    // segments (or anything else) into the download URL.
    private static bool IsValidTag(string tag) =>
        tag.Length is > 0 and <= 64
        && tag.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    /// <summary>
    /// Match the authenticated API-key principal to its gateway. The synthetic
    /// token id is <c>apikey:&lt;id&gt;</c>; the gateway owns that ApiKey id.
    /// </summary>
    private static async Task<Gateway?> ResolveGateway(HttpContext ctx, IAdminStore<Gateway> store, CancellationToken ct)
    {
        if (Caller(ctx)?.Id is not { } tokenId
            || !tokenId.StartsWith("apikey:", StringComparison.Ordinal))
        {
            return null;
        }

        var apiKeyId = tokenId["apikey:".Length..];
        var all = await store.ListAsync(ct);
        return all.FirstOrDefault(g => g.ApiKeyId == apiKeyId);
    }

    private static string Health(Gateway g, DateTimeOffset now)
    {
        if (g.LastHeartbeat is not { } hb)
        {
            return "unknown";
        }

        var age = now - hb;
        if (age <= OnlineWindow)
        {
            return "online";
        }

        return age <= StaleWindow ? "degraded" : "offline";
    }

    private static object Dto(Gateway g, DateTimeOffset now, int chatBacklog = 0) => new
    {
        id = g.Id,
        name = g.Name,
        type = g.Type,
        role = GatewayRole.Normalize(g.Role),
        enabled = g.Enabled,
        health = Health(g, now),
        lastHeartbeat = g.LastHeartbeat,
        version = g.Version,
        targetVersion = g.TargetVersion,
        config = ParseJson(g.ConfigJson),
        status = ParseJson(g.StatusJson),
        // Pending chat-queue backlog — a growing number here usually means
        // the radio is disconnected or a channel binding is wrong (nothing's
        // acking), not that chat itself is broken. See GatewayChatRelayService.
        chatBacklog,
    };

    private static string? StatusString(JsonNode? status, string key) =>
        status?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? StatusInt(JsonNode? status, string key) =>
        status?[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private static bool? StatusBool(JsonNode? status, string key) =>
        status?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>Parse a stored JSON string to a node, or null when empty/invalid.</summary>
    private static JsonNode? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Fire-and-forget live push to any signed-in operator/admin session, same
    // shape the REST list returns, on the "gateway" SignalR channel.
    private static void Push(IHubContext<CotHub> hub, Gateway g, DateTimeOffset now) =>
        _ = hub.Clients.Group(CotHub.AuthenticatedGroup).SendAsync("gateway", Dto(g, now));

    // Publish the gateway's map marker IMMEDIATELY (on place / heartbeat) so it
    // appears within ~1s instead of waiting for GatewayPresenceService's 30s
    // timer — which made "place on map" feel like it did nothing. No-op when the
    // gateway has no lat/lon.
    private static async Task PublishMarkerAsync(
        ICommandHandler<IngestCotCommand, IngestResult> ingest, Gateway g, DateTimeOffset now, CancellationToken ct)
    {
        var marker = GatewayPresenceService.BuildMarkerFor(g, now);
        if (marker is not null)
        {
            await ingest.HandleAsync(
                new IngestCotCommand(marker, GatewayPresenceService.SourceId, GatewayPresenceService.OutChannels, Persist: false), ct);
        }
    }

    /// <summary>
    /// Self-contained POSIX-sh installer with the gateway's real key baked in:
    /// detect arch, create a dedicated unprivileged service user, download the
    /// ft-cot-gateway binary into a service-owned dir (so it can self-update
    /// under ProtectSystem=strict), write config.yaml, then install + enable +
    /// start the hardened systemd unit.
    /// </summary>
    private static string InstallScript(string baseUrl, Gateway g) =>
        $$"""
        #!/bin/sh
        # FT-TAK CoT Gateway installer (generated for gateway {{g.Id}})
        set -eu

        FTTAK_SERVER="{{baseUrl}}"
        FTTAK_API_KEY="{{g.ApiKeyPlain}}"
        FTTAK_GATEWAY_ID="{{g.Id}}"
        FTTAK_GATEWAY_TYPE="{{g.Type}}"
        SVC_USER=ft-cot-gateway
        BIN_DIR=/opt/ft-cot-gateway
        CONF_DIR=/etc/ft-cot-gateway

        if [ "$(id -u)" -ne 0 ]; then
            echo "This installer must run as root (pipe it to: sudo sh)." >&2
            exit 1
        fi

        case "$(uname -m)" in
            x86_64|amd64)   ARCH=amd64 ;;
            aarch64|arm64)  ARCH=arm64 ;;
            armv7l|armv6l)  ARCH=armv7 ;;
            *) echo "Unsupported architecture: $(uname -m)" >&2; exit 1 ;;
        esac

        # Dedicated unprivileged service account (in dialout for USB serial access).
        if ! id -u "$SVC_USER" >/dev/null 2>&1; then
            useradd --system --no-create-home --shell /usr/sbin/nologin "$SVC_USER" 2>/dev/null \
                || adduser --system --no-create-home --shell /usr/sbin/nologin "$SVC_USER" 2>/dev/null || true
        fi
        if getent group dialout >/dev/null 2>&1; then
            usermod -aG dialout "$SVC_USER" 2>/dev/null || true
        fi

        # Binary lives in a service-user-owned dir so the daemon can self-update
        # (download + atomic rename) under ProtectSystem=strict, which keeps /usr
        # read-only. The unit grants write via ReadWritePaths below.
        BIN_URL="https://github.com/mattronix/ft-cot-gateway/releases/latest/download/ft-cot-gateway-linux-${ARCH}"
        echo "Downloading ft-cot-gateway (${ARCH}) from ${BIN_URL}"
        install -d "$BIN_DIR" "$CONF_DIR"
        # Stage in the target dir then atomically rename over the binary: a plain
        # in-place write (curl -o the live path) fails with ETXTBSY when the
        # service is already running that binary (e.g. a reinstall/upgrade).
        TMP_BIN="$(mktemp "$BIN_DIR/.ft-cot-gateway.XXXXXX")"
        curl -fsSL "$BIN_URL" -o "$TMP_BIN"
        chmod 0755 "$TMP_BIN"
        mv -f "$TMP_BIN" "$BIN_DIR/ft-cot-gateway"
        chown -R "$SVC_USER":"$SVC_USER" "$BIN_DIR"

        umask 077
        cat > "$CONF_DIR/config.yaml" <<EOF
        server: "${FTTAK_SERVER}"
        apiKey: "${FTTAK_API_KEY}"
        gatewayId: "${FTTAK_GATEWAY_ID}"
        type: "${FTTAK_GATEWAY_TYPE}"
        EOF
        chown -R "$SVC_USER":"$SVC_USER" "$CONF_DIR"
        chmod 0750 "$CONF_DIR"
        chmod 0640 "$CONF_DIR/config.yaml"

        cat > /etc/systemd/system/ft-cot-gateway.service <<EOF
        [Unit]
        Description=FT-TAK CoT Gateway
        After=network-online.target
        Wants=network-online.target

        [Service]
        Type=simple
        User=${SVC_USER}
        Group=${SVC_USER}
        SupplementaryGroups=dialout
        ExecStart=${BIN_DIR}/ft-cot-gateway --config ${CONF_DIR}/config.yaml
        Restart=always
        RestartSec=5
        StartLimitIntervalSec=0
        NoNewPrivileges=true
        ProtectSystem=strict
        ProtectHome=true
        PrivateTmp=true
        ReadWritePaths=${CONF_DIR} ${BIN_DIR}
        RuntimeDirectory=ft-cot-gateway
        DeviceAllow=char-ttyUSB rw
        DeviceAllow=char-ttyACM rw

        [Install]
        WantedBy=multi-user.target
        EOF

        # Host-reboot sibling units: the daemon runs unprivileged
        # (NoNewPrivileges=true above), so it can't sudo/setuid to reboot
        # directly. It instead drops a sentinel file under its own
        # RuntimeDirectory; this root-owned path unit watches for it and fires
        # a oneshot reboot — no sudoers/polkit changes needed.
        cat > /etc/systemd/system/ft-cot-gateway-reboot.path <<EOF
        [Unit]
        Description=Watch for ft-cot-gateway host-reboot requests

        [Path]
        PathExists=/run/ft-cot-gateway/reboot-requested
        Unit=ft-cot-gateway-reboot.service

        [Install]
        WantedBy=multi-user.target
        EOF

        cat > /etc/systemd/system/ft-cot-gateway-reboot.service <<EOF
        [Unit]
        Description=Reboot host on ft-cot-gateway request

        [Service]
        Type=oneshot
        ExecStartPre=-/bin/rm -f /run/ft-cot-gateway/reboot-requested
        ExecStart=/sbin/reboot
        EOF

        if command -v systemctl >/dev/null 2>&1; then
            systemctl daemon-reload
            systemctl enable ft-cot-gateway ft-cot-gateway-reboot.path
            systemctl restart ft-cot-gateway
            systemctl restart ft-cot-gateway-reboot.path
            echo "ft-cot-gateway installed and started (host-reboot watcher armed)."
        else
            echo "systemd not found; start ${BIN_DIR}/ft-cot-gateway manually." >&2
        fi
        """;
}

public sealed record CreateGatewayRequest(string Name, string? Type, JsonElement? Config, string? Role);

public sealed record UpdateGatewayRequest(
    string? Name, JsonElement? Config, bool? Enabled, string? TargetVersion, string? Role);

public sealed record GatewayRegisterRequest(string? Type, string? Version, string? Host);

public sealed record GatewayHeartbeatRequest(string? Status, string? Version, JsonElement? Detail);

public sealed record UpgradeRequest(string[]? Ids, string? Version);

public sealed record GatewaySettingsRequest(bool AutoUpdate, GatewayDefaultsRequest? Defaults);

/// <summary>Fleet-wide defaults a gateway inherits for any field it leaves null.</summary>
public sealed record GatewayDefaultsRequest(
    bool? ChatEnabled, List<MeshChannelBinding>? MeshChannels,
    string? CallsignPrefix, string? CotType, string? GroupName, string? GroupRole,
    int? StaleSeconds, int? HeartbeatSeconds, int? ConfigPollSeconds, bool? Debug);

public sealed record GatewayChatAckRequest(string[]? Ids);

/// <summary>One inbound mesh message the daemon forwards for bridging + audit.
/// <paramref name="MessageType"/> defaults to chat; non-chat kinds (position,
/// nodeinfo, telemetry, unknown) are tracked but not bridged unless
/// <paramref name="AuditOnly"/> carries a daemon-confirmed bridged result.
/// Meshtastic channel indices are 0..7.</summary>
public sealed record GatewayInboundRequest(
    int Index, string? Text, string? NodeId, string? ShortName,
    double Lat, double Lon, bool HasPos, double Snr, int Rssi, int Hops,
    string? MessageType = null, string? PacketId = null, string? Channel = null,
    bool AuditOnly = false, bool Bridged = false, string? Outcome = null,
    string? Detail = null, string? CotUid = null, string? OutChannels = null,
    string? NodeNum = null, string? HwModel = null, string? Role = null,
    string? PublicKey = null, double? Alt = null, int? Battery = null);

/// <summary>Radio-level delivery results for previously-sent outbound messages.</summary>
public sealed record GatewayChatDeliveryRequest(GatewayChatDeliveryResult[]? Results);

public sealed record GatewayChatDeliveryResult(string? Id, bool Ack, string? Reason);
