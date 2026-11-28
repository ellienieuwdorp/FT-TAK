using FrostTak.Api.Realtime;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Application.Presence;

namespace FrostTak.Api;

/// <summary>
/// WebUI / live-map facing endpoints (camelCase JSON), mirroring the FT-ESS
/// <c>MapFtEssEndpoints</c> style. The TAK-client-facing Marti API is a
/// separate endpoint group added in a later phase.
/// </summary>
public static class CotEndpoints
{
    internal sealed record SendCotRequest(string? Callsign);

    public static void MapCotEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", (FtTakOptions options) =>
            Results.Ok(new
            {
                status = "ok",
                provider = options.Database.Provider,
                tcpPort = options.Tcp.Port,
                tlsPort = options.Tls.Port,
                enrollPort = options.Enrollment.EnrollPort,
                secureApiPort = options.Enrollment.SecureApiPort,
            }));

        api.MapGet("/cot/recent", async (
            int? limit,
            HttpContext ctx,
            IQueryHandler<GetRecentCotQuery, IReadOnlyList<Domain.Cot.CotEvent>> query,
            Application.Cot.FocusAreaState focusArea,
            Security.IChannelRouting routing,
            CancellationToken ct) =>
        {
            // RBAC backfill scope, same rule as the live SignalR feed: the
            // caller sees the __ANON__ lane plus the channels they are a member
            // of — administrators included, the role grants no visibility.
            var username = (ctx.Items["AuthToken"] as Domain.Identity.AuthToken)?.Username;
            var visible = Realtime.WebChannelScope.VisibleChannels(routing, username);

            // The focus-area egress gate applies to the backfill too —
            // otherwise events persisted before the gate went live (or past a
            // sources-scoped ingest filter) resurface on every page load.
            var events = await query.HandleAsync(new GetRecentCotQuery(limit ?? 200), ct);
            return Results.Ok(events
                .Where(focusArea.ShouldDeliver)
                .Where(e => Realtime.WebChannelScope.CanSee(e.Channels, visible))
                .Select(e => CotFrameDto.From(e, e.Channels)));
        });

        // includeStale widens the window to 24h so the roster can show devices
        // that are connected but quiet (backgrounded ATAK) as "standby" instead
        // of silently dropping them; the client derives online/standby from
        // lastSeen against the normal presence window.
        api.MapGet("/euds", async (
            bool? includeStale,
            IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Domain.Presence.Eud>> query,
            CancellationToken ct) =>
            Results.Ok(await query.HandleAsync(
                new GetOnlineEudsQuery(includeStale == true ? TimeSpan.FromHours(24) : null), ct)));

        // Re-broadcast a stored object — to everyone (no body/callsign) or to one
        // contact via Marti <dest> addressing (dest-aware fan-out skips every
        // other connection). The event is re-issued with fresh time/stale.
        api.MapPost("/cot/{uid}/send", async (
            string uid,
            SendCotRequest? req,
            Application.Ports.ICotStore store,
            Application.Abstractions.ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest,
            CancellationToken ct) =>
        {
            var latest = await store.GetLatestByUidAsync(uid, ct);
            if (latest is null)
            {
                return Results.NotFound(new { error = "no stored event for uid" });
            }

            var xml = Application.Cot.CotFactory.Retarget(latest.RawXml, clock.UtcNow, req?.Callsign);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:resend"), ct);
            return result.Accepted
                ? Results.Ok(new { uid, sentTo = req?.Callsign ?? "broadcast" })
                : Results.BadRequest(new { error = result.Reason });
        });

        // Inject a CoT document over HTTP (testing / integrations). Body is raw
        // CoT XML; it flows through the exact same CQRS ingestion path as TCP.
        api.MapPost("/cot", async (
            HttpRequest request,
            ICommandHandler<IngestCotCommand, IngestResult> ingest,
            CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body);
            var xml = await reader.ReadToEndAsync(ct);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "http:inject"), ct);
            return result.Accepted
                ? Results.Ok(new { accepted = true, uid = result.Event!.Uid, type = result.Event.Type })
                : Results.BadRequest(new { accepted = false, reason = result.Reason });
        });
    }
}
