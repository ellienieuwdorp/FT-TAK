using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;

namespace FrostTak.Api;

/// <summary>
/// CRUD for channel→mission feed rules (see <see cref="MissionFeedRule"/>).
/// Bearer-gated under /api; the rules are applied live by the mission tracker.
/// </summary>
public static class MissionFeedEndpoints
{
    public static void MapMissionFeedEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/missions/{name}/feeds", (string name, MissionFeedService feeds) =>
            Results.Ok(feeds.For(name)));

        api.MapPost("/missions/{name}/feeds", async (
            string name, MissionFeedRequest req, MissionFeedService feeds,
            IAdminStore<Domain.Missions.Mission> missions, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct))
                .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            if (mission is null)
            {
                return Results.NotFound(new { error = "mission not found" });
            }

            var rule = new MissionFeedRule(
                Guid.NewGuid().ToString("N"),
                mission.Name,
                string.IsNullOrWhiteSpace(req.Channel) ? null : req.Channel.Trim(),
                string.IsNullOrWhiteSpace(req.TypePrefix) ? null : req.TypePrefix.Trim(),
                string.IsNullOrWhiteSpace(req.CallsignGlob) ? null : req.CallsignGlob.Trim(),
                Math.Clamp(req.MaxItems ?? 200, 1, 2000),
                clock.UtcNow);
            feeds.Add(rule);
            return Results.Ok(rule);
        });

        api.MapDelete("/missions/feeds/{id}", (string id, MissionFeedService feeds) =>
            feeds.Remove(id) ? Results.Ok(new { deleted = id }) : Results.NotFound());
    }
}

internal sealed record MissionFeedRequest(string? Channel, string? TypePrefix, string? CallsignGlob, int? MaxItems);
