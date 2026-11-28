using System.Text;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Pki;
using FrostTak.Infrastructure.Identity;
using FrostTak.Infrastructure.Persistence;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api;

/// <summary>
/// The Marti certificate-enrollment API that TAK clients hit over HTTPS on the
/// enroll port (8446): advertise the CA name entries, sign a client CSR against
/// HTTP Basic credentials, and serve the CA truststore. Response shape matches
/// what ATAK/iTAK accept (<c>{ signedCert, ca0, ca1 }</c>).
/// </summary>
public static class MartiEndpoints
{
    private const string ServerVersion = "0.1.0";

    public static void MapMartiEndpoints(this WebApplication app)
    {
        // TAK clients probe these during connect; a 404 here makes them bail.
        app.MapGet("/Marti/api/version", () => Results.Content($"FT-TAK {ServerVersion}", "text/plain"));
        app.MapGet("/Marti/api/version/config", (HttpRequest request) => Results.Json(new
        {
            version = "3",
            type = "ServerConfig",
            data = new { version = $"FT-TAK {ServerVersion}", api = "3", hostname = request.Host.Host },
            nodeId = NodeId,
        }));

        // Contact list — connected EUDs, so clients see each other.
        app.MapGet("/Marti/api/clientEndPoints", async (
            IDbContextFactory<TakDbContext> factory, ISystemClock clock, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var euds = await db.Euds.AsNoTracking().ToListAsync(ct);
            var online = clock.UtcNow.AddMinutes(-5);
            var data = euds
                .Where(e => !string.IsNullOrEmpty(e.Callsign))
                .Select(e => new
                {
                    callsign = e.Callsign,
                    uid = e.Uid,
                    username = "anonymous",
                    lastEventTime = e.LastSeen.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    lastStatus = e.LastSeen >= online ? "Connected" : "Disconnected",
                });
            return Results.Json(new { version = 3, type = "com.bbn.marti.remote.ClientEndpoint", nodeId = NodeId, data });
        });

        // The O/OU the client stamps into its CSR subject.
        app.MapGet("/Marti/api/tls/config", (FtTakOptions options) =>
        {
            var xml =
                "<ns2:certificateConfig xmlns=\"http://bbn.com/marti/xml/config\" xmlns:ns2=\"com.bbn.marti.config\">" +
                "<nameEntries>" +
                $"<nameEntry name=\"O\" value=\"{Esc(options.CaOrganization)}\"/>" +
                $"<nameEntry name=\"OU\" value=\"{Esc(options.CaOrganizationalUnit)}\"/>" +
                "</nameEntries></ns2:certificateConfig>";
            return Results.Content(xml, "text/plain; charset=UTF-8");
        });

        app.MapPost("/Marti/api/tls/signClient/v2", async (
            HttpRequest request, DevCertificateAuthority ca, FtTakOptions options, IAdminStore<User> users,
            IAdminStore<IssuedCertificate> certs, IAdminStore<OtsQrToken> qrTokens, ISystemClock clock,
            CancellationToken ct) =>
        {
            var enroller = await AuthenticateBasic(request, users, qrTokens, ca, clock, ct);
            if (enroller is null)
            {
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            }

            using var reader = new StreamReader(request.Body);
            var csr = NormalizeCsr(await reader.ReadToEndAsync(ct));

            try
            {
                var signed = ca.SignCsr(csr, options.CertValidityDays);

                // Bind the certificate to the enrolling identity: the CSR common
                // name must be the authenticated user. Without this, any valid
                // login could mint a certificate for any CN (impersonation).
                if (!string.Equals(signed.CommonName, enroller.Username, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new
                    {
                        success = false,
                        error = $"CSR common name '{signed.CommonName}' must match the authenticated user '{enroller.Username}'",
                    }, statusCode: 403);
                }

                await certs.AddAsync(new IssuedCertificate
                {
                    Id = signed.SerialNumber,
                    CommonName = signed.CommonName,
                    SerialNumber = signed.SerialNumber,
                    IssuedAt = clock.UtcNow,
                    NotAfter = signed.NotAfter,
                    // CN == username is enforced above, so the cert is the
                    // enrolling account's by construction.
                    Username = enroller.Username,
                }, ct);

                var caBody = StripPem(ca.CaPem());
                var signedBody = StripPem(signed.Pem);

                // Response shape is negotiated on Accept, mirroring OTS: ATAK
                // sends "application/xml" and only parses the TAK Server XML
                // enrollment document (JSON makes it abort enrollment without
                // even an error toast); iTAK wants the JSON body served as
                // text/plain; JSON otherwise (curl, scripts, the portal).
                var accept = request.Headers.Accept.ToString();
                if (accept.Contains("application/json") || accept.Contains("*/*") || string.IsNullOrWhiteSpace(accept))
                {
                    return Results.Json(new { signedCert = signedBody, ca0 = caBody, ca1 = caBody });
                }

                if (accept.Contains("text/plain"))
                {
                    var json = System.Text.Json.JsonSerializer.Serialize(
                        new { signedCert = signedBody, ca0 = caBody, ca1 = caBody });
                    return Results.Content(json, "text/plain; charset=UTF-8");
                }

                var xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    $"<enrollment><signedCert>{signedBody}</signedCert><ca>{caBody}</ca></enrollment>";
                return Results.Content(xml, "application/xml; charset=UTF-8");
            }
            catch (Exception ex)
            {
                return Results.Json(new { success = false, error = ex.Message }, statusCode: 400);
            }
        });

        // v1 path: auth probe only (ATAK uses v2 for the actual CSR).
        app.MapPost("/Marti/api/tls/signClient", async (
            HttpRequest request, IAdminStore<User> users, IAdminStore<OtsQrToken> qrTokens,
            DevCertificateAuthority ca, ISystemClock clock, CancellationToken ct) =>
            await AuthenticateBasic(request, users, qrTokens, ca, clock, ct) is null ? Results.Unauthorized() : Results.Ok());

        // CA truststore for the TAK client to validate the server (password: atakatak).
        app.MapGet("/Marti/api/tls/truststore", (DevCertificateAuthority ca) =>
            Results.File(ca.TruststorePfx(), "application/x-pkcs12", "truststore-root.p12"));

        // Probed by ATAK before group/package operations; a 404 aborts the whole
        // API session on the client ("socket is closed"). false = channels off.
        app.MapGet("/Marti/api/groups/groupCacheEnabled", () =>
            Results.Json(new { version = "3", type = "java.lang.Boolean", nodeId = NodeId, data = false }));

        // Channels the client can subscribe to (each group appears IN + OUT).
        app.MapGet("/Marti/api/groups/all", async (
            IAdminStore<Domain.Access.Group> groups, ISystemClock clock, CancellationToken ct) =>
        {
            var all = (await groups.ListAsync(ct)).ToList();
            if (all.Count == 0)
            {
                all.Add(new Domain.Access.Group { Name = "__ANON__", Description = "" });
            }

            var created = clock.UtcNow.ToString("yyyy-MM-dd");
            var data = new List<object>();
            var bitpos = 2;
            foreach (var g in all)
            {
                foreach (var direction in new[] { "IN", "OUT" })
                {
                    data.Add(new
                    {
                        name = g.Name,
                        direction,
                        created,
                        type = "SYSTEM",
                        bitpos,
                        active = true,
                        description = g.Description ?? "",
                    });
                }

                bitpos++;
            }

            return Results.Json(new { version = "3", type = "com.bbn.marti.remote.groups.Group", nodeId = NodeId, data });
        });

        // Data Sync missions for the given tool (default "public").
        app.MapGet("/Marti/api/missions", async (
            string? tool, bool? passwordProtected, IAdminStore<Domain.Missions.Mission> missions, CancellationToken ct) =>
        {
            var wanted = string.IsNullOrWhiteSpace(tool) ? null : tool;
            var data = (await missions.ListAsync(ct))
                .Where(m => wanted is null || string.Equals(m.Tool, wanted, StringComparison.OrdinalIgnoreCase))
                .Select(MissionJson)
                .ToList();

            return Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data });
        });

        // Single mission detail (client fetches before subscribing).
        app.MapGet("/Marti/api/missions/{name}", async (
            string name, IAdminStore<Domain.Missions.Mission> missions, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            return mission is null
                ? Results.Json(new { success = false, error = $"Mission {name} not found" }, statusCode: 404)
                : Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { MissionJson(mission) } });
        });

        // Create (or update) a mission — what ATAK/iTAK call to make a Data Sync
        // mission. Query params carry everything; the creator becomes the owner.
        app.MapMethods("/Marti/api/missions/{name}", new[] { "PUT", "POST" }, async (
            string name, HttpRequest request, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData,
            ICommandHandler<Application.Cot.IngestCotCommand, Application.Cot.IngestResult> ingest,
            ISystemClock clock, CancellationToken ct) =>
        {
            var description = request.Query["description"].ToString();
            var tool = request.Query["tool"].ToString();
            var creatorUid = request.Query["creatorUid"].ToString();
            if (string.IsNullOrWhiteSpace(creatorUid))
            {
                creatorUid = request.Query["uid"].ToString();
            }

            var existing = await FindMissionAsync(missions, name, ct);
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(description))
                {
                    existing.Description = description;
                }

                await missions.UpdateAsync(existing, ct);
                return Results.Json(
                    new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { MissionJson(existing) } },
                    statusCode: 200);
            }

            var mission = new Domain.Missions.Mission
            {
                Id = Guid.NewGuid().ToString(),
                Name = name,
                Description = string.IsNullOrWhiteSpace(description) ? null : description,
                Tool = string.IsNullOrWhiteSpace(tool) ? "public" : tool,
                CreatorUid = string.IsNullOrWhiteSpace(creatorUid) ? null : creatorUid,
                CreateTime = clock.UtcNow,
            };
            await missions.AddAsync(mission, ct);

            // Journal the creation and announce it on the TAK net (t-x-m-n), so
            // other EUDs see the new mission appear without refreshing.
            missionData.RecordChange(new MissionChangeEntry(
                "CREATE_MISSION", mission.Name, mission.Id, mission.CreateTime, mission.CreatorUid, null, null));
            await ingest.HandleAsync(new Application.Cot.IngestCotCommand(
                BuildMissionCot("t-x-m-n", "CREATE", mission, clock.UtcNow), "server:mission"), ct);

            // New-mission response carries the owner role + a token, like TAK Server.
            return Results.Json(new
            {
                version = "3",
                type = "Mission",
                nodeId = NodeId,
                data = new[] { WithOwner(MissionJson(mission)) },
            }, statusCode: 201);
        });

        app.MapDelete("/Marti/api/missions/{name}", async (
            string name, IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs, MissionDataService missionData,
            ICommandHandler<Application.Cot.IngestCotCommand, Application.Cot.IngestResult> ingest,
            ISystemClock clock, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { success = false }, statusCode: 404);
            }

            await missions.DeleteAsync(mission.Id, ct);
            foreach (var s in (await subs.ListAsync(ct)).Where(s =>
                         string.Equals(s.MissionName, mission.Name, StringComparison.OrdinalIgnoreCase)))
            {
                await subs.DeleteAsync(s.Id, ct);
            }

            missionData.PurgeMission(mission.Name);
            await ingest.HandleAsync(new Application.Cot.IngestCotCommand(
                BuildMissionCot("t-x-m-d", "DELETE", mission, clock.UtcNow), "server:mission"), ct);
            return Results.Json(new { success = true });
        });

        // Subscribe a client to a mission. The response MUST be an object with the
        // full mission + role + token (status 201); anything less and the client
        // reports "Mission has been deleted / you no longer have access". We never
        // 403 on group: a client in no group defaults to __ANON__, which is where
        // missions live.
        app.MapPut("/Marti/api/missions/{name}/subscription", async (
            string name, string? uid, IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs,
            Security.IMissionRouting routing, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { success = false, error = $"Cannot find mission {name}" }, statusCode: 404);
            }

            // Persist (idempotently) so the subscriber roster and later
            // mission-scoped routing know who is in the mission.
            var clientUid = uid ?? "";
            var existing = (await subs.ListAsync(ct)).FirstOrDefault(s =>
                string.Equals(s.MissionName, mission.Name, StringComparison.OrdinalIgnoreCase) &&
                s.ClientUid == clientUid);
            if (existing is null && clientUid.Length > 0)
            {
                var role = string.Equals(mission.CreatorUid, clientUid, StringComparison.Ordinal)
                    ? "MISSION_OWNER"
                    : "MISSION_SUBSCRIBER";
                await subs.AddAsync(new Domain.Missions.MissionSubscription
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MissionName = mission.Name,
                    ClientUid = clientUid,
                    Username = "anonymous",
                    Role = role,
                    CreateTime = clock.UtcNow,
                }, ct);
            }

            if (clientUid.Length > 0)
            {
                routing.AddMember(mission.Name, clientUid); // live <dest mission> fan-out
            }

            return Results.Json(new
            {
                version = "3",
                type = "com.bbn.marti.sync.model.MissionSubscription",
                nodeId = NodeId,
                data = new
                {
                    token = Guid.NewGuid().ToString("N"),
                    clientUid,
                    mission = MissionJson(mission),
                    username = "anonymous",
                    createTime = MartiIso(existing?.CreateTime ?? clock.UtcNow),
                    role = string.Equals(mission.CreatorUid, clientUid, StringComparison.Ordinal) ? OwnerRole : SubscriberRole,
                },
            }, statusCode: 201);
        });

        app.MapDelete("/Marti/api/missions/{name}/subscription", async (
            string name, string? uid, IAdminStore<Domain.Missions.MissionSubscription> subs,
            Security.IMissionRouting routing, CancellationToken ct) =>
        {
            foreach (var s in (await subs.ListAsync(ct)).Where(s =>
                         string.Equals(s.MissionName, name, StringComparison.OrdinalIgnoreCase) &&
                         (uid is null || s.ClientUid == uid)))
            {
                await subs.DeleteAsync(s.Id, ct);
            }

            routing.RemoveMember(name, uid);
            return Results.Ok();
        });

        app.MapGet("/Marti/api/missions/{name}/subscriptions", async (
            string name, IAdminStore<Domain.Missions.MissionSubscription> subs, CancellationToken ct) =>
        {
            // OTS returns the clientUid list here (ATAK's subscriber roster).
            var data = (await subs.ListAsync(ct))
                .Where(s => string.Equals(s.MissionName, name, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.ClientUid)
                .ToList();
            return Results.Json(new { version = "3", type = "MissionSubscription", nodeId = NodeId, data });
        });

        app.MapGet("/Marti/api/missions/{name}/subscriptions/roles", (string name) =>
            Results.Json(new { version = "3", type = "MissionSubscription", nodeId = NodeId, data = Array.Empty<object>() }));

        // Invitations — ATAK fetches these on connect and per mission; a 404 here
        // surfaces as "failed to get invitations". No invite system yet → empty.
        var emptyInvites = Results.Json(new
        {
            version = "3", type = "MissionInvitation", nodeId = NodeId,
            data = Array.Empty<object>(), messages = Array.Empty<object>(),
        });
        foreach (var route in new[]
                 {
                     "/Marti/api/missions/all/invitations",
                     "/Marti/api/missions/invitations",
                     "/Marti/api/missions/{name}/invitations",
                     "/Marti/api/missions/guid/{guid}/invitations",
                 })
        {
            app.MapGet(route, () => emptyInvites);
        }

        // Free-text mission log (ATAK's Log tab reads this in addition to the
        // change feed). Operator log entries aren't modelled yet → empty list.
        app.MapGet("/Marti/api/missions/{name}/log", async (
            string name, IAdminStore<Domain.Missions.Mission> missions, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            return mission is null
                ? Results.Json(new { success = false, error = $"Mission {name} not found" }, statusCode: 404)
                : Results.Json(new { version = "3", type = "com.bbn.marti.sync.model.LogEntry", nodeId = NodeId, data = Array.Empty<object>() });
        });

        app.MapGet("/Marti/api/missions/guid/{guid}/log", () =>
            Results.Json(new { version = "3", type = "com.bbn.marti.sync.model.LogEntry", nodeId = NodeId, data = Array.Empty<object>() }));

        // Accept a posted log entry (ATAK writes notes to the mission log).
        app.MapPost("/Marti/api/missions/logs/entries", () =>
            Results.Json(new { version = "3", type = "com.bbn.marti.sync.model.LogEntry", nodeId = NodeId, data = Array.Empty<object>() }));

        // Change feed: the journal (ADD_CONTENT / REMOVE_CONTENT / …) with a
        // synthetic CREATE_MISSION for missions that predate the journal.
        app.MapGet("/Marti/api/missions/{name}/changes", async (
            string name, int? secago, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, Application.Ports.ICotStore cotStore,
            FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { version = "3", type = "MissionChange", nodeId = NodeId, data = Array.Empty<object>() });
            }

            return await MissionChangesAsync(mission, secago, missionData, cotStore, options, clock, ct);
        });

        // The mission's current CoT set: the newest stored event per associated uid.
        app.MapGet("/Marti/api/missions/{name}/cot", async (
            string name, MissionDataService missionData, Application.Ports.ICotStore cotStore, CancellationToken ct) =>
            await MissionCotAsync(name, missionData, cotStore, ct));

        // Associate map items with a mission ({"uids":[…]}); every addition lands
        // in the change feed so other subscribers pull it on their next sync.
        app.MapPut("/Marti/api/missions/{name}/contents", async (
            string name, HttpRequest request, string? creatorUid,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            ISystemClock clock, Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { success = false }, statusCode: 404);
            }

            return await MissionContentsPutAsync(mission, request, creatorUid, missionData, clock, broker, cotStore, ct);
        });

        app.MapDelete("/Marti/api/missions/{name}/contents", async (
            string name, string? uid, string? creatorUid,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            ISystemClock clock, Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { success = false }, statusCode: 404);
            }

            return await MissionContentsDeleteAsync(mission, uid, creatorUid, missionData, clock, broker, cotStore, ct);
        });

        MapGuidAliases(app);
    }

    // --- shared mission route cores (used by both name and guid routes) ---

    private static async Task<IResult> MissionChangesAsync(
        Domain.Missions.Mission mission, int? secago, MissionDataService missionData,
        Application.Ports.ICotStore cotStore, FtTakOptions options, ISystemClock clock, CancellationToken ct)
    {
        var entries = missionData.ChangesFor(mission.Name).ToList();
        if (entries.Count == 0 || entries.All(e => e.Type != "CREATE_MISSION"))
        {
            entries.Add(new MissionChangeEntry(
                "CREATE_MISSION", mission.Name, mission.Id, mission.CreateTime, mission.CreatorUid, null, null));
        }

        var cutoff = secago is > 0 ? clock.UtcNow.AddSeconds(-secago.Value) : (DateTimeOffset?)null;
        var data = new List<object>();
        foreach (var e in entries.Where(e => cutoff is null || e.Timestamp >= cutoff))
        {
            object? details = null;
            if (e.ContentUid is not null)
            {
                var evt = await cotStore.GetLatestByUidAsync(e.ContentUid, ct);
                details = new
                {
                    type = evt?.Type ?? "",
                    callsign = evt?.Callsign ?? "",
                    location = new { lat = evt?.Point.Lat ?? 0, lon = evt?.Point.Lon ?? 0 },
                };
            }

            object? contentResource = null;
            if (e.ContentHash is not null &&
                SyncContentEndpoints.Find(options, e.ContentHash) is { } content)
            {
                contentResource = new
                {
                    filename = content.Name,
                    hash = content.Hash,
                    keywords = content.Keywords,
                    mimeType = content.Mime,
                    name = content.Name,
                    size = content.Size,
                    submissionTime = MartiIso(content.SubmissionTime),
                    submitter = content.Submitter,
                    uid = content.Uid,
                    expiration = -1,
                };
            }

            data.Add(new
            {
                isFederatedChange = false,
                type = e.Type,
                missionName = e.MissionName,
                timestamp = MartiIso(e.Timestamp),
                serverTime = MartiIso(clock.UtcNow),
                creatorUid = e.CreatorUid ?? "",
                missionGuid = e.MissionGuid,
                contentUid = e.ContentUid,
                details,
                contentResource,
            });
        }

        return Results.Json(new { version = "3", type = "MissionChange", nodeId = NodeId, data });
    }

    private static async Task<IResult> MissionCotAsync(
        string name, MissionDataService missionData, Application.Ports.ICotStore cotStore, CancellationToken ct)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><events>");
        foreach (var entry in missionData.UidsFor(name))
        {
            var evt = await cotStore.GetLatestByUidAsync(entry.Uid, ct);
            if (evt is not null)
            {
                sb.Append(evt.RawXml);
            }
        }

        sb.Append("</events>");
        return Results.Content(sb.ToString(), "application/xml");
    }

    private static async Task<IResult> MissionContentsPutAsync(
        Domain.Missions.Mission mission, HttpRequest request, string? creatorUid,
        MissionDataService missionData, ISystemClock clock,
        Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore, CancellationToken ct)
    {
        var body = await System.Text.Json.JsonSerializer.DeserializeAsync<ContentsRequest>(
            request.Body, JsonWeb, ct) ?? new ContentsRequest(null, null);
        foreach (var uid in body.Uids ?? [])
        {
            if (missionData.AddUid(mission.Name, uid, clock.UtcNow, creatorUid))
            {
                missionData.RecordChange(new MissionChangeEntry(
                    "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, creatorUid, uid, null));
                await MissionChangeBroadcaster.PushAsync(
                    broker, cotStore, clock, mission, "ADD_CONTENT", uid, creatorUid, ct);
            }
        }

        // File/attachment content (uploaded through /Marti/sync/upload) is
        // associated by hash and journals with a contentResource.
        foreach (var hash in body.Hashes ?? [])
        {
            missionData.RecordChange(new MissionChangeEntry(
                "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, creatorUid, null, hash));
            await MissionChangeBroadcaster.PushAsync(
                broker, cotStore, clock, mission, "ADD_CONTENT", hash, creatorUid, ct);
        }

        return Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { MissionJson(mission) } });
    }

    private static async Task<IResult> MissionContentsDeleteAsync(
        Domain.Missions.Mission mission, string? uid, string? creatorUid,
        MissionDataService missionData, ISystemClock clock,
        Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore, CancellationToken ct)
    {
        if (uid is not null && missionData.RemoveUid(mission.Name, uid))
        {
            missionData.RecordChange(new MissionChangeEntry(
                "REMOVE_CONTENT", mission.Name, mission.Id, clock.UtcNow, creatorUid, uid, null));
            await MissionChangeBroadcaster.PushAsync(
                broker, cotStore, clock, mission, "REMOVE_CONTENT", uid, creatorUid, ct);
        }

        return Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { MissionJson(mission) } });
    }

    // --- guid route aliases ---------------------------------------------------
    // ATAK addresses missions by guid at least as often as by name
    // (/Marti/api/missions/guid/{guid}/…); OTS registers both forms for every
    // route. These aliases resolve the guid to the mission and run the same
    // logic as the name-based routes.
    private static void MapGuidAliases(WebApplication app)
    {
        app.MapGet("/Marti/api/missions/guid/{guid}", async (
            string guid, IAdminStore<Domain.Missions.Mission> missions, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { success = false, error = "Mission not found" }, statusCode: 404)
                : Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { MissionJson(mission) } });
        });

        app.MapPut("/Marti/api/missions/guid/{guid}/subscription", async (
            string guid, string? uid, HttpContext ctx,
            IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs,
            Security.IMissionRouting routing, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            if (mission is null)
            {
                return Results.Json(new { success = false, error = "Mission not found" }, statusCode: 404);
            }

            var clientUid = uid ?? "";
            var existing = (await subs.ListAsync(ct)).FirstOrDefault(s =>
                string.Equals(s.MissionName, mission.Name, StringComparison.OrdinalIgnoreCase) &&
                s.ClientUid == clientUid);
            if (existing is null && clientUid.Length > 0)
            {
                await subs.AddAsync(new Domain.Missions.MissionSubscription
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MissionName = mission.Name,
                    ClientUid = clientUid,
                    Username = "anonymous",
                    Role = string.Equals(mission.CreatorUid, clientUid, StringComparison.Ordinal)
                        ? "MISSION_OWNER"
                        : "MISSION_SUBSCRIBER",
                    CreateTime = clock.UtcNow,
                }, ct);
            }

            if (clientUid.Length > 0)
            {
                routing.AddMember(mission.Name, clientUid);
            }

            return Results.Json(new
            {
                version = "3",
                type = "com.bbn.marti.sync.model.MissionSubscription",
                nodeId = NodeId,
                data = new
                {
                    token = Guid.NewGuid().ToString("N"),
                    clientUid,
                    mission = MissionJson(mission),
                    username = "anonymous",
                    createTime = MartiIso(existing?.CreateTime ?? clock.UtcNow),
                    role = string.Equals(mission.CreatorUid, clientUid, StringComparison.Ordinal) ? OwnerRole : SubscriberRole,
                },
            }, statusCode: 201);
        });

        app.MapDelete("/Marti/api/missions/guid/{guid}/subscription", async (
            string guid, string? uid,
            IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs,
            Security.IMissionRouting routing, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            if (mission is null)
            {
                return Results.Ok();
            }

            foreach (var s in (await subs.ListAsync(ct)).Where(s =>
                         string.Equals(s.MissionName, mission.Name, StringComparison.OrdinalIgnoreCase) &&
                         (uid is null || s.ClientUid == uid)))
            {
                await subs.DeleteAsync(s.Id, ct);
            }

            routing.RemoveMember(mission.Name, uid);
            return Results.Ok();
        });

        // The caller's role in the mission (ATAK checks after subscribing).
        app.MapGet("/Marti/api/missions/guid/{guid}/role", async (
            string guid, string? clientUid, IAdminStore<Domain.Missions.Mission> missions, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            if (mission is null)
            {
                return Results.Json(new { success = false }, statusCode: 404);
            }

            var role = string.Equals(mission.CreatorUid, clientUid, StringComparison.Ordinal) ? OwnerRole : SubscriberRole;
            return Results.Json(new { version = "3", type = "MissionRole", nodeId = NodeId, data = role });
        });

        app.MapGet("/Marti/api/missions/guid/{guid}/subscriptions/roles", async (
            string guid, IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            var data = mission is null
                ? []
                : (await subs.ListAsync(ct))
                    .Where(s => string.Equals(s.MissionName, mission.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(s => (object)new
                    {
                        clientUid = s.ClientUid,
                        username = s.Username,
                        createTime = MartiIso(s.CreateTime),
                        role = s.Role == "MISSION_OWNER" ? OwnerRole : SubscriberRole,
                    })
                    .ToList();
            return Results.Json(new { version = "3", type = "MissionSubscription", nodeId = NodeId, data });
        });

        // changes / cot / contents by guid: resolve the mission, then run the
        // SAME core logic as the name-based routes.
        app.MapGet("/Marti/api/missions/guid/{guid}/changes", async (
            string guid, int? secago, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, Application.Ports.ICotStore cotStore,
            FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { version = "3", type = "MissionChange", nodeId = NodeId, data = Array.Empty<object>() })
                : await MissionChangesAsync(mission, secago, missionData, cotStore, options, clock, ct);
        });

        app.MapGet("/Marti/api/missions/guid/{guid}/cot", async (
            string guid, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, Application.Ports.ICotStore cotStore, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Content("<?xml version=\"1.0\" encoding=\"UTF-8\"?><events/>", "application/xml")
                : await MissionCotAsync(mission.Name, missionData, cotStore, ct);
        });

        app.MapPut("/Marti/api/missions/guid/{guid}/contents", async (
            string guid, HttpRequest request, string? creatorUid,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            ISystemClock clock, Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { success = false }, statusCode: 404)
                : await MissionContentsPutAsync(mission, request, creatorUid, missionData, clock, broker, cotStore, ct);
        });

        app.MapDelete("/Marti/api/missions/guid/{guid}/contents", async (
            string guid, string? uid, string? creatorUid,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            ISystemClock clock, Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { success = false }, statusCode: 404)
                : await MissionContentsDeleteAsync(mission, uid, creatorUid, missionData, clock, broker, cotStore, ct);
        });
    }

    private sealed record ContentsRequest(List<string>? Uids, List<string>? Hashes);

    private static readonly System.Text.Json.JsonSerializerOptions JsonWeb =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    // Mission lifecycle CoT (t-x-m-n create / t-x-m-d delete) broadcast to the
    // net so clients refresh their mission lists.
    private static string BuildMissionCot(string cotType, string missionAction, Domain.Missions.Mission m, DateTimeOffset now)
    {
        var t = MartiIso(now);
        var s = MartiIso(now + TimeSpan.FromHours(1));
        string X(string v) => System.Security.SecurityElement.Escape(v) ?? v;
        return $"<event version=\"2.0\" uid=\"{Guid.NewGuid()}\" type=\"{cotType}\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               "<point lat=\"0\" lon=\"0\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               $"<detail><mission type=\"{missionAction}\" tool=\"{X(m.Tool)}\" name=\"{X(m.Name)}\" " +
               $"guid=\"{X(m.Id)}\" authorUid=\"{X(m.CreatorUid ?? "")}\"/></detail></event>";
    }

    private const string NodeId = "FrostTak-01";

    // The three Marti mission role constants (type + permission set).
    private static readonly object SubscriberRole =
        new { type = "MISSION_SUBSCRIBER", permissions = new[] { "MISSION_READ", "MISSION_WRITE" } };

    private static readonly object OwnerRole = new
    {
        type = "MISSION_OWNER",
        permissions = new[]
        {
            "MISSION_MANAGE_FEEDS", "MISSION_SET_PASSWORD", "MISSION_WRITE", "MISSION_MANAGE_LAYERS",
            "MISSION_UPDATE_GROUPS", "MISSION_DELETE", "MISSION_SET_ROLE", "MISSION_READ",
        },
    };

    private static string MartiIso(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Domain.Missions.Mission?> FindMissionAsync(
        IAdminStore<Domain.Missions.Mission> missions, string name, CancellationToken ct) =>
        (await missions.ListAsync(ct))
            .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    // Marti Mission object (mission.to_json). Every field is always present —
    // the TAK client rejects missions with a missing/mis-shaped field.
    private static object MissionJson(Domain.Missions.Mission m) => new
    {
        name = m.Name,
        description = m.Description ?? "",
        chatRoom = "",
        baseLayer = "",
        bbox = "",
        path = "",
        classification = "",
        tool = string.IsNullOrWhiteSpace(m.Tool) ? "public" : m.Tool,
        keywords = Array.Empty<string>(),
        creatorUid = m.CreatorUid ?? "",
        createTime = MartiIso(m.CreateTime),
        externalData = Array.Empty<object>(),
        feeds = Array.Empty<object>(),
        mapLayers = Array.Empty<object>(),
        inviteOnly = false,
        expiration = -1,
        guid = MissionGuid(m),
        uids = Array.Empty<object>(),
        contents = Array.Empty<object>(),
        passwordProtected = false,
        missionChanges = Array.Empty<object>(),
        // OTS emits group OBJECTS; a bare string array breaks the client parser.
        groups = new object[] { new { id = 1, name = "__ANON__" } },
        defaultRole = SubscriberRole,
        owner = (object?)null,
        qr_code = "",
    };

    /// <summary>
    /// The mission guid on the wire MUST be a real UUID (ATAK parses it as
    /// java.util.UUID). Legacy admin-created missions have short hex ids — map
    /// them to a deterministic UUID derived from the id so guid routes resolve.
    /// </summary>
    private static string MissionGuid(Domain.Missions.Mission m)
    {
        if (Guid.TryParse(m.Id, out var g))
        {
            return g.ToString();
        }

        var bytes = System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("ft-tak-mission:" + m.Id));
        return new Guid(bytes).ToString();
    }

    private static bool GuidMatches(Domain.Missions.Mission m, string guid) =>
        string.Equals(m.Id, guid, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(MissionGuid(m), guid, StringComparison.OrdinalIgnoreCase);

    // The create response adds the creator's owner role + a mission token on top
    // of the standard mission object.
    private static object WithOwner(object missionJson)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(missionJson)!.AsObject();
        node["ownerRole"] = System.Text.Json.JsonSerializer.SerializeToNode(OwnerRole);
        node["token"] = Guid.NewGuid().ToString("N");
        return node;
    }

    private static async Task<User?> AuthenticateBasic(
        HttpRequest request, IAdminStore<User> users, IAdminStore<OtsQrToken> qrTokens,
        DevCertificateAuthority ca, ISystemClock clock, CancellationToken ct)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
        }
        catch (FormatException)
        {
            return null;
        }

        var sep = decoded.IndexOf(':');
        if (sep < 0)
        {
            return null;
        }

        var username = decoded[..sep];
        var password = decoded[(sep + 1)..];
        var user = (await users.ListAsync(ct))
            .FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        if (user is not { Enabled: true })
        {
            return null;
        }

        if (user.PasswordHash is { Length: > 0 } hash && PasswordHasher.Verify(password, hash))
        {
            return user;
        }

        // OTS fallback: the QR one-time enrollment JWT is accepted as the Basic
        // password (Token.verify_token) — this is what the tak://…&token= QR
        // hands ATAK, so without it portal-issued QR credentials cannot enroll.
        return await Ots.OtsJwt.VerifyAsync(username, password, qrTokens, ca, clock, ct) ? user : null;
    }

    private static string NormalizeCsr(string body)
    {
        var csr = body.Trim();
        return csr.Contains("BEGIN CERTIFICATE REQUEST", StringComparison.Ordinal)
            ? csr
            : $"-----BEGIN CERTIFICATE REQUEST-----\n{csr}\n-----END CERTIFICATE REQUEST-----";
    }

    private static string StripPem(string pem)
    {
        var sb = new StringBuilder();
        foreach (var line in pem.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("-----", StringComparison.Ordinal))
            {
                continue;
            }

            sb.Append(trimmed).Append('\n');
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static string Esc(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
