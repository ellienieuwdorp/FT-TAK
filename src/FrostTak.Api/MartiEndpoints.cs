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
            Events.AuditLog audit, CancellationToken ct) =>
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
                    var deniedUid = request.Query["clientUid"].ToString();
                    audit.Record(enroller.Username, "eud.enroll.denied", deniedUid,
                        $"CSR CN '{signed.CommonName}' does not match the authenticated user",
                        Security.ClientIp.From(request.HttpContext),
                        string.IsNullOrWhiteSpace(deniedUid) ? null : deniedUid);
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

                var clientUid = request.Query["clientUid"].ToString();
                audit.Record(enroller.Username, "eud.enroll",
                    string.IsNullOrWhiteSpace(clientUid) ? signed.CommonName : clientUid,
                    $"certificate issued, CN={signed.CommonName}, expires {signed.NotAfter:yyyy-MM-dd}",
                    Security.ClientIp.From(request.HttpContext),
                    string.IsNullOrWhiteSpace(clientUid) ? null : clientUid);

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
                // Log the detail server-side; don't echo exception text (which can
                // carry crypto/internal specifics) back to the enrolling client.
                app.Logger.LogWarning(ex, "signClient CSR processing failed");
                return Results.Json(new { success = false, error = "certificate signing failed" }, statusCode: 400);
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
        // API session on the client ("socket is closed"). true = the server
        // hosts channels: ATAK shows the channel list and PUTs selections back.
        app.MapGet("/Marti/api/groups/groupCacheEnabled", () =>
            Results.Json(new { version = "3", type = "java.lang.Boolean", nodeId = NodeId, data = true }));

        // The caller's channels — RBAC-scoped like OTS's group_marti_api: one
        // row per direction the caller actually holds ("IN" = publish, "OUT" =
        // receive), active reflecting THE CALLING DEVICE's own mute overlay
        // (keyed by clientUid; absent = the "device:default" lane). Channels
        // the caller is not a member of are absent entirely — admins included;
        // an admin DEVICE only sees the channels its user is subscribed to.
        // A direction with no assigned channels falls back to __ANON__, exactly
        // mirroring what ChannelRoutingService routes for this identity.
        app.MapGet("/Marti/api/groups/all", async (
            HttpContext ctx, string? clientUid,
            IAdminStore<Domain.Access.Group> groups,
            IAdminStore<Domain.Access.UserChannel> subs,
            IAdminStore<Domain.Access.DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            IDbContextFactory<TakDbContext> factory,
            ISystemClock clock, CancellationToken ct) =>
        {
            var username = await Security.CallerGroups.ResolveUsernameAsync(ctx, factory, clientUid, ct);
            var (publish, receive, overlay) = await LoadChannelGrantsAsync(
                username, clientUid, subs, deviceMutes, groupMembers, groupChannels, ct);

            // Per-direction __ANON__ fallback (same rule as the routing table:
            // no ASSIGNED channels for a direction → that direction broadcasts).
            // Active comes from the device overlay too — a muted fallback must
            // read back inactive or the selector could never re-enable it.
            overlay.TryGetValue(AnonChannel, out var anonOv);
            if (publish.Count == 0)
            {
                publish[AnonChannel] = new ChannelGrant(!anonOv.Out, null);
            }

            if (receive.Count == 0)
            {
                receive[AnonChannel] = new ChannelGrant(!anonOv.In, null);
            }

            var byName = new Dictionary<string, Domain.Access.Group>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in await groups.ListAsync(ct))
            {
                byName.TryAdd(g.Name, g);
            }

            var names = publish.Keys.Union(receive.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var bits = AssignBits(names, byName);

            var data = new List<object>();
            foreach (var n in names)
            {
                byName.TryGetValue(n, out var g);
                var created = (g?.CreatedAt ?? clock.UtcNow).ToString("yyyy-MM-dd");
                if (publish.TryGetValue(n, out var p))
                {
                    data.Add(new
                    {
                        name = n, direction = "IN", created, type = "SYSTEM",
                        bitpos = bits[n], active = p.Active, description = g?.Description ?? "",
                    });
                }

                if (receive.TryGetValue(n, out var r))
                {
                    data.Add(new
                    {
                        name = n, direction = "OUT", created, type = "SYSTEM",
                        bitpos = bits[n], active = r.Active, description = g?.Description ?? "",
                    });
                }
            }

            app.Logger.LogInformation(
                "Marti groups/all: identity={User} (cert={Cert}, clientUid={ClientUid}) -> [{Names}]",
                username ?? "(anonymous)",
                ctx.Connection.ClientCertificate?.GetNameInfo(
                    System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) ?? "-",
                clientUid ?? "-", string.Join(", ", names));
            return Results.Json(new { version = "3", type = "com.bbn.marti.remote.groups.Group", nodeId = NodeId, data });
        });

        // ATAK's channel selection: the device PUTs the group rows with their
        // active flags after the user toggles channels. Persisted as mute rows
        // on THE CALLING DEVICE's overlay (device_channel_mutes, keyed by
        // clientUid) and pushed into live routing, so deselecting a channel
        // stops its traffic immediately — for this device only; the user's
        // other devices and web sessions keep their own tuning. Identity for
        // this MUTATION is the mTLS cert CN or VERIFIED Basic credentials only
        // — the spoofable clientUid is merely the overlay KEY inside the
        // verified user's own namespace and must not let one device mute
        // another user's channels.
        app.MapPut("/Marti/api/groups/active", async (
            HttpContext ctx, string? clientUid,
            IAdminStore<Domain.Access.UserChannel> subs,
            IAdminStore<Domain.Access.DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            FrostTak.Application.Ports.IAuthVerifier authVerifier,
            Security.IChannelRouting routing, CancellationToken ct) =>
        {
            var username = await ResolveToggleIdentityAsync(ctx, authVerifier, ct);
            if (string.IsNullOrEmpty(username))
            {
                // Loud by design: a device whose toggle lands here thinks it
                // deselected a channel while the server keeps routing it.
                app.Logger.LogWarning(
                    "Marti groups/active REJECTED — no verifiable identity (no client cert, Basic unverified); " +
                    "clientUid={ClientUid}, remote={Remote}. The device's channel toggle was NOT applied.",
                    clientUid ?? "-", ctx.Connection.RemoteIpAddress);
                return Results.Json(
                    new { success = false, error = "Groups are only supported on SSL connections" },
                    statusCode: 400);
            }

            // Every rejection of a device toggle is logged loudly: a silently
            // ignored PUT leaves the device UI claiming a channel is off while
            // the server keeps routing it — invisible without these lines.
            IResult Reject(int code, string error, string? detail = null)
            {
                app.Logger.LogWarning(
                    "Marti groups/active REJECTED ({Code} {Error}) for {User} (clientUid={ClientUid}){Detail} — the device's channel toggle was NOT applied.",
                    code, error, username, clientUid ?? "-", detail is null ? "" : $" entry={detail}");
                return Results.Json(new { success = false, error }, statusCode: code);
            }

            System.Text.Json.JsonDocument body;
            try
            {
                body = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            }
            catch (System.Text.Json.JsonException)
            {
                return Reject(400, "Invalid JSON body");
            }

            using var doc = body;
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return Reject(400, "Invalid JSON body", doc.RootElement.ValueKind.ToString());
            }

            var deviceUid = Domain.Access.DeviceChannelMute.Normalize(clientUid);
            var (publish, receive, _) = await LoadChannelGrantsAsync(
                username, deviceUid, subs, deviceMutes, groupMembers, groupChannels, ct);

            // Validate every entry BEFORE applying any (OTS rolls the whole
            // request back on a bad entry; our stores commit row-by-row, so
            // up-front validation is what keeps the all-or-nothing contract).
            var entries = new List<(string Name, string Direction, bool Active)>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var raw = el.GetRawText();
                var snippet = raw.Length > 200 ? raw[..200] : raw;

                var direction = el.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                el.TryGetProperty("direction", out var d) &&
                                d.ValueKind == System.Text.Json.JsonValueKind.String
                    ? d.GetString() : null;
                if (direction is not ("IN" or "OUT"))
                {
                    return Reject(400, "Direction must be IN or OUT", snippet);
                }

                if (!el.TryGetProperty("active", out var a) ||
                    a.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                {
                    return Reject(400, "The active attribute must be true or false", snippet);
                }

                var name = el.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String
                    ? n.GetString() : null;
                if (string.IsNullOrEmpty(name))
                {
                    return Reject(400, "Group name is required", snippet);
                }

                // Membership gate. ATAK's channel UI round-trips BOTH direction
                // rows per channel even when groups/all advertised only one —
                // captured live: it synthesized an _ADS-B_/IN publish row for a
                // receive-only member, and the all-or-nothing 403 discarded the
                // whole batch INCLUDING the user's real _AIS_ mute. An entry for
                // a direction the caller does not hold is therefore SKIPPED
                // (acknowledged, not applied) as long as they hold the channel
                // at all; only a wholly-unheld channel keeps the OTS-parity 403,
                // so membership probing stays rejected.
                var side = direction == "IN" ? publish : receive;
                var other = direction == "IN" ? receive : publish;
                if (!side.ContainsKey(name) && !(name == AnonChannel && side.Count == 0))
                {
                    if (other.ContainsKey(name) || (name == AnonChannel && other.Count == 0))
                    {
                        app.Logger.LogInformation(
                            "Marti groups/active: {User} sent {Entry} for a direction they hold no grant in — skipped (ATAK sends both directions per channel)",
                            username, $"{name}/{direction}");
                        continue;
                    }

                    return Reject(403, $"{username} is not in the {name} group", snippet);
                }

                entries.Add((name, direction, a.GetBoolean()));
            }

            var changed = false;
            foreach (var (name, direction, active) in entries)
            {
                changed |= await ApplyToggleAsync(
                    deviceMutes, username, deviceUid, name, direction, active, publish, receive, ct);
            }

            if (changed)
            {
                await routing.RefreshAsync(ct);
            }

            app.Logger.LogInformation(
                "Marti groups/active: {User} (clientUid={ClientUid}) set [{Entries}]; routing {Refreshed}",
                username, clientUid ?? "-",
                string.Join(", ", entries.Select(e => $"{e.Name}/{e.Direction}={(e.Active ? "on" : "OFF")}")),
                changed ? "refreshed" : "unchanged");
            if (changed)
            {
                // A deselect mutes ONE DEVICE only — the web map and the user's
                // other devices stay live; audit which device tuned what.
                var audit = ctx.RequestServices.GetRequiredService<Events.AuditLog>();
                audit.Record(username, "channel.toggle", deviceUid,
                    "device=" + deviceUid + ": " +
                    string.Join(", ", entries.Select(e => $"{e.Name}/{e.Direction}={(e.Active ? "on" : "off")}")),
                    Security.ClientIp.From(ctx), clientUid);
            }

            return Results.Content("");
        });

        // Bit-vector variant of the selection PUT — what ATAK's channel
        // selector actually sends. The body is the COMPLETE active set: a JSON
        // array of bitpos values (the same bitpos groups/all advertised); any
        // of the caller's channels whose bitpos is absent is deselected — both
        // directions, a channel toggle in TAK is one unit.
        app.MapPut("/Marti/api/groups/activebits", async (
            HttpContext ctx, string? clientUid,
            IAdminStore<Domain.Access.Group> groups,
            IAdminStore<Domain.Access.UserChannel> subs,
            IAdminStore<Domain.Access.DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            FrostTak.Application.Ports.IAuthVerifier authVerifier,
            Security.IChannelRouting routing, CancellationToken ct) =>
        {
            var username = await ResolveToggleIdentityAsync(ctx, authVerifier, ct);
            if (string.IsNullOrEmpty(username))
            {
                app.Logger.LogWarning(
                    "Marti groups/activebits REJECTED — no verifiable identity (no client cert, Basic unverified); " +
                    "clientUid={ClientUid}, remote={Remote}. The device's channel toggle was NOT applied.",
                    clientUid ?? "-", ctx.Connection.RemoteIpAddress);
                return Results.Json(
                    new { success = false, error = "Groups are only supported on SSL connections" },
                    statusCode: 400);
            }

            // Loud rejections, same rationale as groups/active: a dropped
            // toggle must be visible in the logs, never a silent 400.
            IResult Reject(int code, string error, string? detail = null)
            {
                app.Logger.LogWarning(
                    "Marti groups/activebits REJECTED ({Code} {Error}) for {User} (clientUid={ClientUid}){Detail} — the device's channel toggle was NOT applied.",
                    code, error, username, clientUid ?? "-", detail is null ? "" : $" body={detail}");
                return Results.Json(new { success = false, error }, statusCode: code);
            }

            System.Text.Json.JsonDocument body;
            try
            {
                body = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            }
            catch (System.Text.Json.JsonException)
            {
                return Reject(400, "Invalid JSON body");
            }

            using var doc = body;
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return Reject(400, "Invalid JSON body", doc.RootElement.ValueKind.ToString());
            }

            var bits = new HashSet<int>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetInt32(out var bit))
                {
                    bits.Add(bit);
                }
                else if (el.ValueKind == System.Text.Json.JsonValueKind.String && int.TryParse(el.GetString(), out var sbit))
                {
                    bits.Add(sbit);
                }
                else
                {
                    var raw = doc.RootElement.GetRawText();
                    return Reject(400, "activebits body must be an array of bit positions",
                        raw.Length > 200 ? raw[..200] : raw);
                }
            }

            var deviceUid = Domain.Access.DeviceChannelMute.Normalize(clientUid);
            var (publish, receive, overlay) = await LoadChannelGrantsAsync(
                username, deviceUid, subs, deviceMutes, groupMembers, groupChannels, ct);

            // Same per-direction __ANON__ fallback rows groups/all advertised —
            // they are toggleable like any other listed row. Overlay-derived
            // Active so an unchanged full-vector PUT stays a no-op.
            overlay.TryGetValue(AnonChannel, out var anonOv);
            if (publish.Count == 0)
            {
                publish[AnonChannel] = new ChannelGrant(!anonOv.Out, null);
            }

            if (receive.Count == 0)
            {
                receive[AnonChannel] = new ChannelGrant(!anonOv.In, null);
            }

            var byName = new Dictionary<string, Domain.Access.Group>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in await groups.ListAsync(ct))
            {
                byName.TryAdd(g.Name, g);
            }

            var names = publish.Keys.Union(receive.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var bitByName = AssignBits(names, byName);

            var changed = false;
            foreach (var n in names)
            {
                var active = bits.Contains(bitByName[n]);
                if (publish.ContainsKey(n))
                {
                    changed |= await ApplyToggleAsync(
                        deviceMutes, username, deviceUid, n, "IN", active, publish, receive, ct);
                }

                if (receive.ContainsKey(n))
                {
                    changed |= await ApplyToggleAsync(
                        deviceMutes, username, deviceUid, n, "OUT", active, publish, receive, ct);
                }
            }

            if (changed)
            {
                await routing.RefreshAsync(ct);
            }

            app.Logger.LogInformation(
                "Marti groups/activebits: {User} (clientUid={ClientUid}) bits [{Bits}] -> active [{Active}]; routing {Refreshed}",
                username, clientUid ?? "-", string.Join(',', bits.OrderBy(b => b)),
                string.Join(", ", names.Where(n => bits.Contains(bitByName[n]))),
                changed ? "refreshed" : "unchanged");
            if (changed)
            {
                var audit = ctx.RequestServices.GetRequiredService<Events.AuditLog>();
                audit.Record(username, "channel.toggle", deviceUid,
                    $"device={deviceUid}: active [{string.Join(", ", names.Where(n => bits.Contains(bitByName[n])))}], inactive [{string.Join(", ", names.Where(n => !bits.Contains(bitByName[n])))}]",
                    Security.ClientIp.From(ctx), clientUid);
            }

            return Results.Content("");
        });

        // Post-selection probe some clients make; OTS-parity static shape.
        app.MapGet("/Marti/api/groups/update/{username}", (string username) =>
            Results.Json(new { version = "", type = "", data = true, messages = new[] { "" }, nodeId = NodeId }));

        // Data Sync missions for the given tool (default "public").
        app.MapGet("/Marti/api/missions", async (
            string? tool, bool? passwordProtected, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, Application.Ports.ICotStore cotStore, FtTakOptions options,
            IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct) =>
        {
            var wanted = string.IsNullOrWhiteSpace(tool) ? null : tool;
            var data = new List<object>();
            foreach (var m in (await missions.ListAsync(ct))
                .Where(m => wanted is null || string.Equals(m.Tool, wanted, StringComparison.OrdinalIgnoreCase)))
            {
                data.Add(await MissionJsonFullAsync(m, missionData, cotStore, options, packages, ct));
            }

            return Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data });
        });

        // Single mission detail (client fetches before subscribing).
        app.MapGet("/Marti/api/missions/{name}", async (
            string name, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, Application.Ports.ICotStore cotStore, FtTakOptions options,
            IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            return mission is null
                ? Results.Json(new { success = false, error = $"Mission {name} not found" }, statusCode: 404)
                : Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { await MissionJsonFullAsync(mission, missionData, cotStore, options, packages, ct) } });
        });

        // Create (or update) a mission — what ATAK/iTAK call to make a Data Sync
        // mission. Query params carry everything; the creator becomes the owner.
        app.MapMethods("/Marti/api/missions/{name}", new[] { "PUT", "POST" }, async (
            string name, HttpRequest request, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData,
            ICommandHandler<Application.Cot.IngestCotCommand, Application.Cot.IngestResult> ingest,
            ISystemClock clock, Application.Ports.ICotStore cotStore, FtTakOptions options,
            IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct) =>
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
                    new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { await MissionJsonFullAsync(existing, missionData, cotStore, options, packages, ct) } },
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
            Security.IMissionRouting routing, ISystemClock clock,
            MissionDataService missionData, Application.Ports.ICotStore cotStore, FtTakOptions options,
            IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct) =>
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
                    mission = await MissionJsonFullAsync(mission, missionData, cotStore, options, packages, ct),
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
            IAdminStore<Domain.DataPackages.DataPackage> packages,
            FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { version = "3", type = "MissionChange", nodeId = NodeId, data = Array.Empty<object>() });
            }

            return await MissionChangesAsync(mission, secago, missionData, cotStore, packages, options, clock, ct);
        });

        // Latest stored CoT for one uid, as raw XML — the resolution path ATAK
        // uses when it knows a uid (from a mission change, a link, or a
        // go-to) but has no local copy; without it the client sits on
        // "searching for <callsign> on <server>…" forever. 404 when nothing
        // is stored under the uid, exactly like TAK Server.
        app.MapGet("/Marti/api/cot/xml/{uid}", async (
            string uid, Application.Ports.ICotStore cotStore, CancellationToken ct) =>
        {
            var evt = await cotStore.GetLatestByUidAsync(uid, ct);
            return evt is null
                ? Results.NotFound()
                : Results.Content(evt.RawXml, "application/xml");
        });

        // Every stored revision for the uid (track history), oldest-first in
        // an <events> wrapper — TAK Server's /cot/xml/{uid}/all.
        app.MapGet("/Marti/api/cot/xml/{uid}/all", async (
            string uid, Application.Ports.ICotStore cotStore, CancellationToken ct) =>
        {
            var history = await cotStore.GetHistoryAsync(null, null, uid, 1000, ct);
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><events>");
            foreach (var (evt, _) in history)
            {
                sb.Append(evt.RawXml);
            }

            sb.Append("</events>");
            return Results.Content(sb.ToString(), "application/xml");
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
            FtTakOptions options, IAdminStore<Domain.DataPackages.DataPackage> packages,
            CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { success = false }, statusCode: 404);
            }

            return await MissionContentsPutAsync(mission, request, creatorUid, missionData, clock, broker, cotStore, options, packages, ct);
        });

        app.MapDelete("/Marti/api/missions/{name}/contents", async (
            string name, string? uid, string? creatorUid,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            ISystemClock clock, Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            FtTakOptions options, IAdminStore<Domain.DataPackages.DataPackage> packages,
            CancellationToken ct) =>
        {
            var mission = await FindMissionAsync(missions, name, ct);
            if (mission is null)
            {
                return Results.Json(new { success = false }, statusCode: 404);
            }

            return await MissionContentsDeleteAsync(mission, uid, creatorUid, missionData, clock, broker, cotStore, options, packages, ct);
        });

        MapGuidAliases(app);
    }

    // --- shared mission route cores (used by both name and guid routes) ---

    private static async Task<IResult> MissionChangesAsync(
        Domain.Missions.Mission mission, int? secago, MissionDataService missionData,
        Application.Ports.ICotStore cotStore, IAdminStore<Domain.DataPackages.DataPackage> packages,
        FtTakOptions options, ISystemClock clock, CancellationToken ct)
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
            else if (e.ContentHash is not null)
            {
                // Hash not in the sync store — data-package-backed content
                // (e.g. an elevation package attached to the mission). The
                // sync/content download route already resolves these by hash;
                // mirror that fallback here so the change announces with real
                // metadata instead of a null resource.
                var dp = (await packages.ListAsync(ct)).FirstOrDefault(p => p.Hash == e.ContentHash);
                if (dp is not null)
                {
                    contentResource = new
                    {
                        filename = dp.Name,
                        hash = dp.Hash,
                        keywords = (List<string>)[],
                        mimeType = dp.MimeType ?? "application/zip",
                        name = dp.Name,
                        size = dp.SizeBytes,
                        submissionTime = MartiIso(dp.CreatedAt),
                        submitter = "server",
                        uid = dp.Id,
                        expiration = -1,
                    };
                }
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
        Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
        FtTakOptions options, IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct)
    {
        var body = await System.Text.Json.JsonSerializer.DeserializeAsync<ContentsRequest>(
            request.Body, JsonWeb, ct) ?? new ContentsRequest(null, null);
        foreach (var uid in body.Uids ?? [])
        {
            if (missionData.AddUid(mission.Name, uid, clock.UtcNow, creatorUid))
            {
                missionData.RecordChange(new MissionChangeEntry(
                    "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, creatorUid, uid, null));
                // Attach-time snapshot: lets the web "restore to map" rebuild the
                // item even after its uid is deleted from the CoT store.
                var latest = await cotStore.GetLatestByUidAsync(uid, ct);
                missionData.SnapshotCot(uid, latest?.RawXml, latest?.Channels);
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

        return Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { await MissionJsonFullAsync(mission, missionData, cotStore, options, packages, ct) } });
    }

    private static async Task<IResult> MissionContentsDeleteAsync(
        Domain.Missions.Mission mission, string? uid, string? creatorUid,
        MissionDataService missionData, ISystemClock clock,
        Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
        FtTakOptions options, IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct)
    {
        if (uid is not null && missionData.RemoveUid(mission.Name, uid))
        {
            missionData.RecordChange(new MissionChangeEntry(
                "REMOVE_CONTENT", mission.Name, mission.Id, clock.UtcNow, creatorUid, uid, null));
            await MissionChangeBroadcaster.PushAsync(
                broker, cotStore, clock, mission, "REMOVE_CONTENT", uid, creatorUid, ct);
        }

        return Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { await MissionJsonFullAsync(mission, missionData, cotStore, options, packages, ct) } });
    }

    // --- guid route aliases ---------------------------------------------------
    // ATAK addresses missions by guid at least as often as by name
    // (/Marti/api/missions/guid/{guid}/…); OTS registers both forms for every
    // route. These aliases resolve the guid to the mission and run the same
    // logic as the name-based routes.
    private static void MapGuidAliases(WebApplication app)
    {
        app.MapGet("/Marti/api/missions/guid/{guid}", async (
            string guid, IAdminStore<Domain.Missions.Mission> missions,
            MissionDataService missionData, Application.Ports.ICotStore cotStore, FtTakOptions options,
            IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { success = false, error = "Mission not found" }, statusCode: 404)
                : Results.Json(new { version = "3", type = "Mission", nodeId = NodeId, data = new[] { await MissionJsonFullAsync(mission, missionData, cotStore, options, packages, ct) } });
        });

        app.MapPut("/Marti/api/missions/guid/{guid}/subscription", async (
            string guid, string? uid, HttpContext ctx,
            IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Missions.MissionSubscription> subs,
            Security.IMissionRouting routing, ISystemClock clock,
            MissionDataService missionData, Application.Ports.ICotStore cotStore, FtTakOptions options,
            IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct) =>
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
                    mission = await MissionJsonFullAsync(mission, missionData, cotStore, options, packages, ct),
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
            IAdminStore<Domain.DataPackages.DataPackage> packages,
            FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { version = "3", type = "MissionChange", nodeId = NodeId, data = Array.Empty<object>() })
                : await MissionChangesAsync(mission, secago, missionData, cotStore, packages, options, clock, ct);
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
            FtTakOptions options, IAdminStore<Domain.DataPackages.DataPackage> packages,
            CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { success = false }, statusCode: 404)
                : await MissionContentsPutAsync(mission, request, creatorUid, missionData, clock, broker, cotStore, options, packages, ct);
        });

        app.MapDelete("/Marti/api/missions/guid/{guid}/contents", async (
            string guid, string? uid, string? creatorUid,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            ISystemClock clock, Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            FtTakOptions options, IAdminStore<Domain.DataPackages.DataPackage> packages,
            CancellationToken ct) =>
        {
            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m => GuidMatches(m, guid));
            return mission is null
                ? Results.Json(new { success = false }, statusCode: 404)
                : await MissionContentsDeleteAsync(mission, uid, creatorUid, missionData, clock, broker, cotStore, options, packages, ct);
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

    private const string AnonChannel = Security.ChannelRoutingService.Anon;

    /// <summary>
    /// One direction of a caller's channel membership: whether it is currently
    /// active (not muted in the CALLING DEVICE's overlay) and the per-user
    /// subscription row backing it — null when the grant is inherited from a
    /// group (Access Control GroupChannel), which has no per-user row. Internal
    /// so the web self-service tuner (/api/channels/mine) shares the exact same
    /// grant assembly and toggle semantics as the device selector.
    /// </summary>
    internal sealed record ChannelGrant(bool Active, Domain.Access.UserChannel? Row);

    /// <summary>
    /// Identity allowed to MUTATE the channel selection: the mTLS client-cert
    /// CN, else VERIFIED Basic credentials. The clientUid→EUD-owner binding the
    /// read path accepts is spoofable by anyone who knows a device uid, so it
    /// must never authorize muting another user's channels.
    /// </summary>
    private static async Task<string?> ResolveToggleIdentityAsync(
        HttpContext ctx, FrostTak.Application.Ports.IAuthVerifier authVerifier, CancellationToken ct)
    {
        var username = ctx.Connection.ClientCertificate?
            .GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
        if (!string.IsNullOrEmpty(username))
        {
            return username;
        }

        if (Security.CallerGroups.BasicCredentials(ctx) is { } creds &&
            await authVerifier.VerifyAsync(creds.Username, creds.Password, ct))
        {
            return creds.Username;
        }

        return null;
    }

    /// <summary>
    /// One stable bitpos per channel (shared by its IN and OUT rows AND by the
    /// activebits selector, so the vector a device sends back maps to the same
    /// channels it was shown): the stored OTS bitpos when present, else
    /// __ANON__'s fixed 2, else fabricated from 3 up in the caller's (sorted)
    /// list order.
    /// </summary>
    private static Dictionary<string, int> AssignBits(
        IEnumerable<string> names, IReadOnlyDictionary<string, Domain.Access.Group> byName)
    {
        var bits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nextBit = 3;
        foreach (var n in names)
        {
            bits[n] = byName.TryGetValue(n, out var g) && g.Bitpos > 0
                ? g.Bitpos
                : n == AnonChannel ? 2 : nextBit++;
        }

        return bits;
    }

    /// <summary>
    /// Apply one channel toggle (direction "IN" = publish = MutedOut, "OUT" =
    /// receive = MutedIn) as a mute flag on THE CALLING DEVICE's overlay row —
    /// grants (user_channels) are never written. One overlay row per (user,
    /// device, channel) is reused across directions; a write that leaves both
    /// flags false deletes the row ("no row = tuned in" is structural).
    /// Returns true when persisted state changed. Shared by the Marti device
    /// selector and the web tuner (ChannelEndpoints /channels/mine, device
    /// "web") so the surfaces can never drift semantically.
    /// </summary>
    internal static async Task<bool> ApplyToggleAsync(
        IAdminStore<Domain.Access.DeviceChannelMute> deviceMutes, string username, string deviceUid,
        string name, string direction, bool active,
        Dictionary<string, ChannelGrant> publish, Dictionary<string, ChannelGrant> receive,
        CancellationToken ct)
    {
        var side = direction == "IN" ? publish : receive;
        if (side.TryGetValue(name, out var grant) && grant.Active == active)
        {
            return false; // already in the desired state
        }

        var row = (await deviceMutes.ListAsync(ct)).FirstOrDefault(m =>
            string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.DeviceUid, deviceUid, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.Channel, name, StringComparison.OrdinalIgnoreCase));

        var changed = false;
        if (row is null)
        {
            if (!active)
            {
                await deviceMutes.AddAsync(new Domain.Access.DeviceChannelMute
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Username = username,
                    DeviceUid = deviceUid,
                    Channel = name,
                    MutedIn = direction == "OUT",
                    MutedOut = direction == "IN",
                }, ct);
                changed = true;
            }
        }
        else
        {
            var muted = !active;
            if (direction == "IN")
            {
                changed = row.MutedOut != muted;
                row.MutedOut = muted;
            }
            else
            {
                changed = row.MutedIn != muted;
                row.MutedIn = muted;
            }

            if (!row.MutedIn && !row.MutedOut)
            {
                await deviceMutes.DeleteAsync(row.Id, ct);
            }
            else if (changed)
            {
                await deviceMutes.UpdateAsync(row, ct);
            }
        }

        side[name] = new ChannelGrant(active, grant?.Row);
        return changed;
    }

    /// <summary>
    /// The channels <paramref name="username"/> may publish into / receive from,
    /// ASSIGNED memberships including muted ones (routing's effective sets come
    /// from ChannelRoutingService; this is the device-facing list where a muted
    /// channel still appears, just inactive). Direct UserChannel subscriptions
    /// first, then group-inherited grants. Active reflects THE CALLING DEVICE's
    /// mute overlay (Normalize(<paramref name="deviceUid"/>): null/empty rides
    /// "device:default"); the overlay is also returned so callers can derive
    /// the __ANON__ fallback row's Active the same way.
    /// </summary>
    internal static async Task<(Dictionary<string, ChannelGrant> Publish, Dictionary<string, ChannelGrant> Receive,
            Dictionary<string, (bool In, bool Out)> Overlay)>
        LoadChannelGrantsAsync(
            string? username,
            string? deviceUid,
            IAdminStore<Domain.Access.UserChannel> subs,
            IAdminStore<Domain.Access.DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            CancellationToken ct)
    {
        var publish = new Dictionary<string, ChannelGrant>(StringComparer.OrdinalIgnoreCase);
        var receive = new Dictionary<string, ChannelGrant>(StringComparer.OrdinalIgnoreCase);
        var overlay = new Dictionary<string, (bool In, bool Out)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(username))
        {
            return (publish, receive, overlay);
        }

        var device = Domain.Access.DeviceChannelMute.Normalize(deviceUid);
        foreach (var m in (await deviceMutes.ListAsync(ct))
                     .Where(m => string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(m.DeviceUid, device, StringComparison.OrdinalIgnoreCase)))
        {
            overlay[m.Channel] = (m.MutedIn, m.MutedOut);
        }

        foreach (var sub in (await subs.ListAsync(ct))
                     .Where(s => string.Equals(s.Username, username, StringComparison.OrdinalIgnoreCase)
                                 && !string.IsNullOrWhiteSpace(s.Channel)))
        {
            overlay.TryGetValue(sub.Channel, out var ov);
            if (sub.CanOut)
            {
                publish[sub.Channel] = new ChannelGrant(!ov.Out, sub);
            }

            if (sub.CanIn)
            {
                receive[sub.Channel] = new ChannelGrant(!ov.In, sub);
            }
        }

        var myGroups = (await groupMembers.ListAsync(ct))
            .Where(m => string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.GroupName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (myGroups.Count > 0)
        {
            foreach (var gc in (await groupChannels.ListAsync(ct))
                         .Where(gc => !string.IsNullOrWhiteSpace(gc.Channel) && myGroups.Contains(gc.GroupName)))
            {
                overlay.TryGetValue(gc.Channel, out var ov);
                if (gc.CanOut && !publish.ContainsKey(gc.Channel))
                {
                    publish[gc.Channel] = new ChannelGrant(!ov.Out, null);
                }

                if (gc.CanIn && !receive.ContainsKey(gc.Channel))
                {
                    receive[gc.Channel] = new ChannelGrant(!ov.In, null);
                }
            }
        }

        return (publish, receive, overlay);
    }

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
    // uids/contents default to empty (correct for a just-created mission); the
    // read paths ATAK syncs from populate them via MissionJsonFullAsync.
    private static object MissionJson(Domain.Missions.Mission m, object[]? uids = null, object[]? contents = null) => new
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
        uids = uids ?? Array.Empty<object>(),
        contents = contents ?? Array.Empty<object>(),
        passwordProtected = false,
        missionChanges = Array.Empty<object>(),
        // OTS emits group OBJECTS; a bare string array breaks the client parser.
        groups = new object[] { new { id = 1, name = "__ANON__" } },
        defaultRole = SubscriberRole,
        owner = (object?)null,
        qr_code = "",
    };

    /// <summary>
    /// The mission with its associated map items ("uids") and attached files
    /// ("contents") populated in Marti wire shape. ATAK materializes mission
    /// map items from the uids entries on download/sync — an empty array reads
    /// as "mission has no content" and leaves the client "searching for X on
    /// server" when it tries to resolve items it only knows from the change
    /// feed. Entry shapes mirror the change feed's details/contentResource.
    /// </summary>
    private static async Task<object> MissionJsonFullAsync(
        Domain.Missions.Mission m, MissionDataService missionData,
        Application.Ports.ICotStore cotStore, FtTakOptions options,
        IAdminStore<Domain.DataPackages.DataPackage> packages, CancellationToken ct)
    {
        var uids = new List<object>();
        foreach (var entry in missionData.UidsFor(m.Name))
        {
            var evt = await cotStore.GetLatestByUidAsync(entry.Uid, ct);
            uids.Add(new
            {
                data = entry.Uid,
                timestamp = MartiIso(entry.AddedAt),
                creatorUid = entry.CreatorUid ?? "",
                details = new
                {
                    type = evt?.Type ?? "",
                    callsign = evt?.Callsign ?? "",
                    location = new { lat = evt?.Point.Lat ?? 0, lon = evt?.Point.Lon ?? 0 },
                },
            });
        }

        var contents = new List<object>();
        foreach (var hash in missionData.FileHashesFor(m.Name))
        {
            if (SyncContentEndpoints.Find(options, hash) is { } content)
            {
                contents.Add(new
                {
                    data = new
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
                    },
                    timestamp = MartiIso(content.SubmissionTime),
                    creatorUid = content.Submitter,
                });
            }
            else if ((await packages.ListAsync(ct)).FirstOrDefault(p => p.Hash == hash) is { } dp)
            {
                // Data-package-backed content (e.g. an attached elevation
                // package) — same fallback the change feed and the
                // sync/content download route use.
                contents.Add(new
                {
                    data = new
                    {
                        filename = dp.Name,
                        hash = dp.Hash,
                        keywords = (List<string>)[],
                        mimeType = dp.MimeType ?? "application/zip",
                        name = dp.Name,
                        size = dp.SizeBytes,
                        submissionTime = MartiIso(dp.CreatedAt),
                        submitter = "server",
                        uid = dp.Id,
                        expiration = -1,
                    },
                    timestamp = MartiIso(dp.CreatedAt),
                    creatorUid = "server",
                });
            }
        }

        return MissionJson(m, uids.ToArray(), contents.ToArray());
    }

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
