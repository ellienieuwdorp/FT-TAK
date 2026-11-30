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
using FrostTak.Api.HostedServices;
using FrostTak.Domain.Gateways;
using FrostTak.Domain.Identity;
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

    public static void MapGatewayEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // --- ADMIN (administrator role, checked in-handler like ApiKeyEndpoints) ---

        api.MapGet("/gateways", async (
            HttpContext ctx, IAdminStore<Gateway> store, ISystemClock clock, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var now = clock.UtcNow;
            var all = await store.ListAsync(ct);
            return Results.Ok(all.OrderBy(g => g.Name).Select(g => Dto(g, now)));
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

            var latest = await releases.ResolveLatestAsync(ct);
            var list = await releases.ListReleasesAsync(ct);
            var auto = settings.List().FirstOrDefault()?.AutoUpdate ?? false;
            return Results.Ok(new
            {
                latest,
                autoUpdate = auto,
                releases = list.Select(r => new
                {
                    tag = r.Tag,
                    name = r.Name,
                    publishedAt = r.PublishedAt,
                    prerelease = r.Prerelease,
                }),
            });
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
            if (!settings.Update(s => s.Id == GatewaySettings.SingletonId, _ => current))
            {
                settings.Add(current);
            }

            audit.Record(caller.Username, "GATEWAY_SETTINGS", "autoUpdate",
                req.AutoUpdate ? "on" : "off", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { autoUpdate = current.AutoUpdate });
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
            return Results.Ok(new { config = ParseJson(gateway.ConfigJson), update });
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

    private static object Dto(Gateway g, DateTimeOffset now) => new
    {
        id = g.Id,
        name = g.Name,
        type = g.Type,
        enabled = g.Enabled,
        health = Health(g, now),
        lastHeartbeat = g.LastHeartbeat,
        version = g.Version,
        targetVersion = g.TargetVersion,
        config = ParseJson(g.ConfigJson),
        status = ParseJson(g.StatusJson),
    };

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
        DeviceAllow=char-ttyUSB rw
        DeviceAllow=char-ttyACM rw

        [Install]
        WantedBy=multi-user.target
        EOF

        if command -v systemctl >/dev/null 2>&1; then
            systemctl daemon-reload
            systemctl enable ft-cot-gateway
            systemctl restart ft-cot-gateway
            echo "ft-cot-gateway installed and started."
        else
            echo "systemd not found; start ${BIN_DIR}/ft-cot-gateway manually." >&2
        fi
        """;
}

public sealed record CreateGatewayRequest(string Name, string? Type, JsonElement? Config);

public sealed record UpdateGatewayRequest(string? Name, JsonElement? Config, bool? Enabled, string? TargetVersion);

public sealed record GatewayRegisterRequest(string? Type, string? Version, string? Host);

public sealed record GatewayHeartbeatRequest(string? Status, string? Version, JsonElement? Detail);

public sealed record UpgradeRequest(string[]? Ids, string? Version);

public sealed record GatewaySettingsRequest(bool AutoUpdate);
