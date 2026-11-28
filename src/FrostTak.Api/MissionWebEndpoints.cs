using FrostTak.Api.Realtime;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;

namespace FrostTak.Api;

/// <summary>
/// Web-client mission surface (bearer-gated /api, camelCase): the operator view
/// lists missions, inspects their items, and adds/removes map objects. Writes go
/// through the same journal as the Marti routes, so ATAK subscribers pick up
/// web-made changes on their next sync and vice versa.
/// </summary>
public static class MissionWebEndpoints
{
    public static void MapMissionWebEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // Mission overview for the operator panel: items + subscriber counts.
        api.MapGet("/missions/overview", async (
            IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs,
            MissionDataService missionData, CancellationToken ct) =>
        {
            var allSubs = await subs.ListAsync(ct);
            var data = (await missions.ListAsync(ct)).Select(m => new
            {
                id = m.Id,
                name = m.Name,
                description = m.Description,
                tool = m.Tool,
                creatorUid = m.CreatorUid,
                createTime = m.CreateTime,
                itemCount = missionData.UidsFor(m.Name).Count,
                subscribers = allSubs
                    .Where(s => string.Equals(s.MissionName, m.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.ClientUid)
                    .ToList(),
            });
            return Results.Ok(data);
        });

        // The mission's current items as map frames (same DTO as /api/cot/recent).
        api.MapGet("/missions/{name}/items", async (
            string name, MissionDataService missionData, ICotStore store, CancellationToken ct) =>
        {
            var items = new List<object>();
            foreach (var entry in missionData.UidsFor(name))
            {
                var evt = await store.GetLatestByUidAsync(entry.Uid, ct);
                if (evt is not null)
                {
                    items.Add(CotFrameDto.From(evt));
                }
            }

            return Results.Ok(items);
        });

        // ATAK-style mission detail: content split into map items / photos /
        // files, plus the human-readable change log.
        api.MapGet("/missions/{name}/detail", async (
            string name, FtTakOptions options,
            IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, ICotStore store, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct))
                .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            if (mission is null)
            {
                return Results.NotFound(new { error = "mission not found" });
            }

            var mapItems = new List<object>();
            foreach (var entry in missionData.UidsFor(name))
            {
                var evt = await store.GetLatestByUidAsync(entry.Uid, ct);
                if (evt is not null)
                {
                    mapItems.Add(CotFrameDto.From(evt));
                }
            }

            var photos = new List<object>();
            var files = new List<object>();
            foreach (var hash in missionData.FileHashesFor(name))
            {
                if (SyncContentEndpoints.Find(options, hash) is not { } c)
                {
                    continue;
                }

                var dto = new { hash = c.Hash, name = c.Name, size = c.Size, mime = c.Mime, submittedAt = c.SubmissionTime };
                (c.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? photos : files).Add(dto);
            }

            // Log entries, newest first, each a short actor/action/target line.
            var log = new List<object>();
            foreach (var c in missionData.ChangesFor(name))
            {
                string action = c.Type switch
                {
                    "CREATE_MISSION" => "created mission",
                    "REMOVE_CONTENT" => "removed",
                    _ => "added",
                };

                string? target = null;
                if (c.ContentUid is not null)
                {
                    var evt = await store.GetLatestByUidAsync(c.ContentUid, ct);
                    target = evt?.Callsign ?? evt?.Type ?? c.ContentUid;
                }
                else if (c.ContentHash is not null)
                {
                    target = SyncContentEndpoints.Find(options, c.ContentHash)?.Name ?? "file";
                }

                log.Add(new
                {
                    type = c.Type,
                    actor = string.IsNullOrWhiteSpace(c.CreatorUid) ? "User" : c.CreatorUid,
                    action,
                    target,
                    timestamp = c.Timestamp,
                });
            }

            return Results.Ok(new
            {
                name = mission.Name,
                description = mission.Description,
                mapItems,
                photos,
                files,
                log,
                counts = new { mapItems = mapItems.Count, photos = photos.Count, files = files.Count },
            });
        });

        // Associate map objects with the mission (journaled as ADD_CONTENT, so
        // ATAK subscribers receive them through the normal change feed).
        api.MapPost("/missions/{name}/items", async (
            string name, MissionItemsRequest req,
            IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, ISystemClock clock,
            Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct))
                .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            if (mission is null)
            {
                return Results.NotFound(new { error = "mission not found" });
            }

            var added = 0;
            foreach (var uid in req.Uids ?? [])
            {
                if (missionData.AddUid(mission.Name, uid, clock.UtcNow, "web"))
                {
                    missionData.RecordChange(new MissionChangeEntry(
                        "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, "web", uid, null));
                    await MissionChangeBroadcaster.PushAsync(
                        broker, cotStore, clock, mission, "ADD_CONTENT", uid, "web", ct);
                    added++;
                }
            }

            return Results.Ok(new { added });
        });

        api.MapDelete("/missions/{name}/items/{uid}", async (
            string name, string uid,
            IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, ISystemClock clock,
            Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct))
                .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            if (mission is null)
            {
                return Results.NotFound(new { error = "mission not found" });
            }

            if (missionData.RemoveUid(mission.Name, uid))
            {
                missionData.RecordChange(new MissionChangeEntry(
                    "REMOVE_CONTENT", mission.Name, mission.Id, clock.UtcNow, "web", uid, null));
                await MissionChangeBroadcaster.PushAsync(
                    broker, cotStore, clock, mission, "REMOVE_CONTENT", uid, "web", ct);
            }

            return Results.Ok(new { removed = uid });
        });
    }
}

internal sealed record MissionItemsRequest(List<string>? Uids);
