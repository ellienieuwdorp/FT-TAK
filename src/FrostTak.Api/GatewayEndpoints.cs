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

        api.MapGet("/gateways/config", async (
            HttpContext ctx, IAdminStore<Gateway> store, CancellationToken ct) =>
        {
            var gateway = await ResolveGateway(ctx, store, ct);
            return gateway is null
                ? Results.NotFound()
                : Results.Ok(ParseJson(gateway.ConfigJson));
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

    // The public base URL baked into the install command + script. Kestrel sits
    // behind nginx and does NOT honour X-Forwarded-Proto, so ctx.Request.Scheme
    // is "http" even on the TLS front — use the configured public hostname
    // (https) when set, falling back to the request only in bare/dev setups.
    private static string BaseUrl(HttpContext ctx, FtTakOptions options) =>
        !string.IsNullOrWhiteSpace(options.BaseHostname)
            ? $"https://{options.BaseHostname}"
            : $"{ctx.Request.Scheme}://{ctx.Request.Host}";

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
    /// detect arch, download the ft-cot-gateway binary, write config.yaml, then
    /// install + enable + start the systemd unit.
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

        BIN_URL="https://github.com/mattronix/ft-cot-gateway/releases/latest/download/ft-cot-gateway-linux-${ARCH}"
        echo "Downloading ft-cot-gateway (${ARCH}) from ${BIN_URL}"
        install -d /usr/local/bin /etc/ft-cot-gateway
        curl -fsSL "$BIN_URL" -o /usr/local/bin/ft-cot-gateway
        chmod 0755 /usr/local/bin/ft-cot-gateway

        umask 077
        cat > /etc/ft-cot-gateway/config.yaml <<EOF
        server: "${FTTAK_SERVER}"
        apiKey: "${FTTAK_API_KEY}"
        gatewayId: "${FTTAK_GATEWAY_ID}"
        type: "${FTTAK_GATEWAY_TYPE}"
        EOF

        cat > /etc/systemd/system/ft-cot-gateway.service <<EOF
        [Unit]
        Description=FT-TAK CoT Gateway
        After=network-online.target
        Wants=network-online.target

        [Service]
        Type=simple
        Environment=FTTAK_SERVER=${FTTAK_SERVER}
        Environment=FTTAK_API_KEY=${FTTAK_API_KEY}
        Environment=FTTAK_GATEWAY_ID=${FTTAK_GATEWAY_ID}
        ExecStart=/usr/local/bin/ft-cot-gateway --config /etc/ft-cot-gateway/config.yaml
        Restart=always
        RestartSec=5

        [Install]
        WantedBy=multi-user.target
        EOF

        if command -v systemctl >/dev/null 2>&1; then
            systemctl daemon-reload
            systemctl enable ft-cot-gateway
            systemctl restart ft-cot-gateway
            echo "ft-cot-gateway installed and started."
        else
            echo "systemd not found; start /usr/local/bin/ft-cot-gateway manually." >&2
        fi
        """;
}

public sealed record CreateGatewayRequest(string Name, string? Type, JsonElement? Config);

public sealed record UpdateGatewayRequest(string? Name, JsonElement? Config, bool? Enabled);

public sealed record GatewayRegisterRequest(string? Type, string? Version, string? Host);

public sealed record GatewayHeartbeatRequest(string? Status, string? Version, JsonElement? Detail);
