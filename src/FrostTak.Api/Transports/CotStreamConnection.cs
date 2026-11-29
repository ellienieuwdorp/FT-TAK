using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Ports;
using FrostTak.Domain.Cot;

namespace FrostTak.Api.Transports;

/// <summary>
/// Drives one TAK client connection over any duplex <see cref="Stream"/>
/// (plaintext NetworkStream or TLS SslStream). Handles the full streaming
/// protocol: XML CoT framing (<c>&lt;event&gt;</c>/<c>&lt;auth&gt;</c>), the
/// <c>t-x-c-t</c> keep-alive ping, the TAK v1 protobuf negotiation
/// (<c>t-x-takp-v/q/r</c>) and switch to <c>0xbf</c>-framed <c>TakMessage</c>,
/// and the fan-out of every other client's events back to this one — re-encoded
/// to whichever wire format this connection negotiated.
/// </summary>
public sealed class CotStreamConnection(
    Stream stream,
    string sourceId,
    ICommandHandler<IngestCotCommand, IngestResult> ingest,
    ICotBroker broker,
    ITakProtocolCodec codec,
    ILogger logger,
    bool enableProtobuf,
    IAuthVerifier? authVerifier = null,
    bool requireAuth = false,
    FrostTak.Api.Security.IMissionRouting? missionRouting = null,
    FrostTak.Api.Security.IChannelRouting? channelRouting = null,
    string? identity = null,
    IEudBindingRecorder? bindingRecorder = null,
    string? certSerial = null,
    DateTimeOffset? certNotBefore = null,
    DateTimeOffset? certNotAfter = null,
    FrostTak.Api.Security.IEudOwnership? ownership = null,
    FrostTak.Application.Cot.FocusAreaState? focusArea = null,
    string? remoteIp = null)
{
    private const int MaxXmlFrameBytes = 512 * 1024;
    private static readonly byte[] EventEnd = "</event>"u8.ToArray();
    private static readonly byte[] AuthEnd = "</auth>"u8.ToArray();

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly List<byte> _buffer = new(16 * 1024);
    private volatile bool _protobuf;
    private volatile bool _authenticated;

    // Who this connection is on the TAK net — learned from its own presence
    // reports; used to honour Marti <dest> addressing in the fan-out.
    private volatile string? _selfCallsign;
    private volatile string? _selfUid;

    // The device uid currently persisted as this connection's EUD↔cert/user
    // binding. Tracks the last-recorded uid (not a bool) so a device that
    // re-pairs to a NEW uid mid-session re-binds, while unchanged repeats stay
    // redundant writes. Seeded from the cert binding at connect.
    private string? _boundUid;

    // This connection's OUT channels (tagged on every event it publishes). The
    // IN side is evaluated per inbound event via channelRouting.Reaches. Keyed
    // by (identity, _selfUid) so each DEVICE rides its own mute overlay;
    // RecordSelfAsync runs before ingest, so _selfUid is set from the first
    // presence frame on — until then (or for a client that never reports
    // presence) the connection rides the "device:default" overlay lane.
    private IReadOnlyCollection<string>? OutChannels =>
        channelRouting?.Resolve(identity, _selfUid).Out.ToArray();

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var ct = link.Token;

        // Seed the device identity from the enrollment cert (serial → uid) BEFORE
        // the fan-out starts, so a client that never sends a parseable self-SA
        // still rides its per-device channel overlay from the first event. A
        // later self-SA (RecordSelfAsync) overrides this if the uid changed.
        await SeedSelfUidFromCertAsync(ct);

        await using var subscription = broker.Subscribe();
        var writer = FanOutAsync(subscription, ct);

        try
        {
            // Streaming TAK clients (ATAK/iTAK) — on BOTH plaintext and TLS —
            // connect and then wait for the server's t-x-takp-v announcement
            // before sending anything; with no greeting they close after 0 bytes
            // (observed: real iTAK on plaintext 8087). So the server speaks first
            // on every streaming listener. We announce, then DECLINE the upgrade
            // request (see DeclineProtobufAsync) to stay on XML.
            if (enableProtobuf)
            {
                await SendXmlAsync(TakNegotiation.BuildVersionSupport(DateTimeOffset.UtcNow), ct);
            }

            // Per the TAK protocol spec the server re-broadcasts TakProtocolSupport
            // once a minute until the client upgrades — some clients only act on a
            // later announcement, so a single shot at connect is not enough.
            var announcer = enableProtobuf ? ReannounceLoopAsync(ct) : Task.CompletedTask;

            await ReadLoopAsync(ct);
            _ = announcer; // ends with the linked token in finally
        }
        finally
        {
            await link.CancelAsync();
            await writer;
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var read = new byte[16 * 1024];
        var first = true;
        long total = 0;
        while (!ct.IsCancellationRequested)
        {
            var n = await stream.ReadAsync(read, ct);
            if (n == 0)
            {
                logger.LogInformation("{Source} peer closed after {Total} bytes", sourceId, total);
                break; // peer closed
            }

            total += n;
            if (first)
            {
                logger.LogDebug("{Source} first {N} bytes", sourceId, n);
                first = false;
            }

            _buffer.AddRange(read.AsSpan(0, n));
            if (!await DrainAsync(ct))
            {
                break; // fatal desync
            }
        }
    }

    /// <summary>Process every complete frame currently buffered. Returns false to close.</summary>
    private async Task<bool> DrainAsync(CancellationToken ct)
    {
        while (true)
        {
            if (_protobuf)
            {
                if (!TakFraming.TryReadStreamingFrame(CollectionsMarshal.AsSpan(_buffer), out var payload, out var consumed, out var corrupt))
                {
                    if (corrupt)
                    {
                        logger.LogWarning("Protobuf stream desync from {Source}; closing", sourceId);
                        return false;
                    }

                    return true; // need more bytes
                }

                _buffer.RemoveRange(0, consumed);
                var evt = codec.DecodeTakMessage(payload);
                if (evt is null)
                {
                    // Control-only frame (TakControl) — or a TakMessage this codec
                    // cannot parse. Logged so a client whose traffic silently
                    // vanishes is diagnosable instead of invisible.
                    logger.LogDebug("{Source} [pb] control or undecodable frame ({Len}B)", sourceId, payload.Length);
                    continue;
                }

                if (TakNegotiation.IsPing(evt))
                {
                    // Echo the ping straight back (same t-x-c-t, same uid): this is
                    // what real TAK clients accept as the keep-alive reply. A
                    // synthesised t-x-c-t-r is ignored and the client times out
                    // (~40s). Re-frame the exact payload we received.
                    logger.LogInformation("{Source} [pb] ping -> echo", sourceId);
                    await SendRawAsync(TakFraming.FrameStreaming(payload), ct);
                }
                else if (!IsControlType(evt.Type))
                {
                    if (requireAuth && !_authenticated)
                    {
                        logger.LogWarning("{Source} dropped CoT before authentication; closing", sourceId);
                        return false;
                    }

                    logger.LogInformation("{Source} [pb] in CoT {Type} {Uid}", sourceId, evt.Type, evt.Uid);
                    await RecordSelfAsync(evt, ct);
                    await ingest.HandleAsync(new IngestCotCommand(evt.RawXml, sourceId, OutChannels), ct);
                    await RecordMissionDestsAsync(evt, ct);
                }
            }
            else
            {
                var end = FindXmlFrameEnd(out var isAuth);
                if (end < 0)
                {
                    if (_buffer.Count > MaxXmlFrameBytes)
                    {
                        logger.LogWarning("XML frame buffer overflow from {Source}; resetting", sourceId);
                        _buffer.Clear();
                    }

                    return true; // need more bytes
                }

                var text = Encoding.UTF8.GetString(_buffer.GetRange(0, end).ToArray());
                _buffer.RemoveRange(0, end);
                if (!await HandleXmlFrameAsync(text, isAuth, ct))
                {
                    return false; // auth rejected
                }
            }
        }
    }

    private async Task<bool> HandleXmlFrameAsync(string frame, bool isAuth, CancellationToken ct)
    {
        if (isAuth)
        {
            return await HandleAuthAsync(frame, ct);
        }

        var start = frame.IndexOf("<event", StringComparison.Ordinal);
        if (start < 0)
        {
            return true; // keep-alive whitespace / prolog only
        }

        var evt = CotXmlParser.TryParse(frame[start..]);
        if (evt is null)
        {
            return true;
        }

        if (TakNegotiation.IsPing(evt))
        {
            await SendXmlAsync(evt.RawXml, ct); // echo the ping back as the keep-alive reply
            return true;
        }

        if (enableProtobuf && TakNegotiation.GetRequestedVersion(evt) is not null)
        {
            await AcceptProtobufAsync(ct);
            return true;
        }

        if (IsControlType(evt.Type))
        {
            return true; // negotiation/keep-alive control CoT is never ingested as data
        }

        if (requireAuth && !_authenticated)
        {
            logger.LogWarning("{Source} dropped CoT before authentication; closing", sourceId);
            return false;
        }

        await RecordSelfAsync(evt, ct);
        await ingest.HandleAsync(new IngestCotCommand(evt.RawXml, sourceId, OutChannels), ct);
        await RecordMissionDestsAsync(evt, ct);
        return true;
    }

    // Resolve this connection's device uid from its client certificate (serial →
    // uid, bound by a past presence report) so a receive-only client that never
    // beacons still keys its per-device channel overlay. Best-effort, and only
    // when the uid is not already known.
    private async Task SeedSelfUidFromCertAsync(CancellationToken ct)
    {
        if (_selfUid is not null || bindingRecorder is null || string.IsNullOrEmpty(certSerial))
        {
            return;
        }

        try
        {
            var uid = await bindingRecorder.UidForCertSerialAsync(certSerial, ct);
            if (!string.IsNullOrEmpty(uid))
            {
                _selfUid = uid;
                _boundUid = uid; // already current — don't re-write it on the first SA
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "{Source} could not seed uid from cert binding", sourceId);
        }
    }

    private async Task RecordSelfAsync(CotEvent evt, CancellationToken ct)
    {
        // Learn/refresh this connection's own device uid from its position
        // reports — the key the per-device channel overlay (mutes) and Marti
        // <dest> matching use. The uid rides EVERY self-SA; the callsign can lag
        // (ATAK's first report after a (re)connect omits <contact>), and that
        // must NOT stop us learning the uid, or the device routes on the user's
        // grants-only base set and ignores its per-device channel mutes.
        if (!CotType.IsPresence(evt.Type) || string.IsNullOrEmpty(evt.Uid))
        {
            return;
        }

        _selfUid = evt.Uid;
        if (evt.Callsign is not null)
        {
            _selfCallsign = evt.Callsign;
        }

        // Persist the EUD↔cert/user binding so a FUTURE connection (even one that
        // never sends a parseable SA) can seed its identity from the cert at
        // connect — and refresh it if the uid changed. The owner name comes from
        // the verified identity (cert CN / <auth> user), NOT the SA callsign, so
        // a callsign-less report still binds. Written once per uid, so a device
        // that re-pairs to a new uid mid-session re-binds.
        if (bindingRecorder is null || _boundUid == evt.Uid
            || (certSerial is null && identity is null))
        {
            return;
        }

        _boundUid = evt.Uid;
        try
        {
            if (certSerial is not null)
            {
                await bindingRecorder.RecordCertEudAsync(certSerial, identity, evt.Uid, ct, certNotBefore, certNotAfter, remoteIp);
            }
            else
            {
                await bindingRecorder.RecordUserEudAsync(identity!, evt.Uid, ct, remoteIp);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Binding is bookkeeping — never let it take down the CoT stream.
            logger.LogWarning(ex, "{Source} failed to record EUD binding", sourceId);
        }
    }

    // Marti addressing: an event whose detail carries <marti><dest …/> entries is
    // delivered ONLY to the addressed contacts (callsign / uid) or, for
    // <dest mission="…"/>, to that mission's subscribers. Events without a marti
    // block broadcast to everyone as before.
    private bool IsAddressedElsewhere(CotEvent evt)
    {
        var dests = ParseDests(evt);
        if (dests.Count == 0)
        {
            return false;
        }

        // Multi-session identity delivery for chat: a DM addressed to ANY device
        // the signed-in user owns reaches every one of their sessions (other
        // devices, web), and the sender's own outgoing message reaches their
        // other sessions too — so chat history stays consistent everywhere.
        if (identity is not null && ownership is not null &&
            evt.Type.StartsWith("b-t-f", StringComparison.Ordinal))
        {
            var mine = dests.Any(d =>
                (d.Uid is not null && Owner(ownership.OwnerOfUid(d.Uid))) ||
                (d.Callsign is not null &&
                    (string.Equals(d.Callsign, identity, StringComparison.OrdinalIgnoreCase) ||
                     Owner(ownership.OwnerOfCallsign(d.Callsign)))));
            if (mine || Owner(ownership.OwnerOfUid(ChatSenderUid(evt))))
            {
                return false;
            }
        }

        // Both sides must be known: a dest without the attribute and a
        // connection that has not yet identified itself must NOT match
        // (null == null would deliver addressed traffic to anonymous links).
        return !dests.Any(d =>
            Matches(d.Callsign, _selfCallsign) ||
            Matches(d.Uid, _selfUid) ||
            (d.Mission is not null && missionRouting is not null && missionRouting.IsMember(d.Mission, _selfUid)));

        bool Owner(string? owner) =>
            owner is not null && string.Equals(owner, identity, StringComparison.OrdinalIgnoreCase);

        static bool Matches(string? dest, string? self) =>
            dest is not null && self is not null &&
            string.Equals(dest, self, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The GeoChat sender's device uid (link@uid, else chatgrp@uid0).</summary>
    private static string? ChatSenderUid(CotEvent evt)
    {
        if (string.IsNullOrEmpty(evt.DetailXml))
        {
            return null;
        }

        try
        {
            var d = XElement.Parse($"<detail>{evt.DetailXml}</detail>");
            return (string?)d.Element("link")?.Attribute("uid")
                   ?? (string?)d.Element("__chat")?.Element("chatgrp")?.Attribute("uid0");
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private readonly record struct MartiDest(string? Callsign, string? Uid, string? Mission);

    private static List<MartiDest> ParseDests(CotEvent evt)
    {
        var detail = evt.DetailXml;
        if (detail is null || !detail.Contains("<marti", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        try
        {
            return XElement.Parse($"<detail>{detail}</detail>")
                .Elements("marti")
                .SelectMany(m => m.Elements("dest"))
                .Select(d => new MartiDest(
                    (string?)d.Attribute("callsign"),
                    (string?)d.Attribute("uid"),
                    (string?)d.Attribute("mission")))
                .ToList();
        }
        catch (System.Xml.XmlException)
        {
            return []; // malformed marti — treat as broadcast rather than drop
        }
    }

    // A mission-addressed event from a subscriber also becomes mission content,
    // so it lands in the change feed / mission CoT for late joiners.
    private async Task RecordMissionDestsAsync(CotEvent evt, CancellationToken ct)
    {
        if (missionRouting is null)
        {
            return;
        }

        foreach (var dest in ParseDests(evt))
        {
            if (dest.Mission is not null)
            {
                await missionRouting.RecordMissionEventAsync(dest.Mission, evt, _selfUid, ct);
            }
        }
    }

    // Accept the protobuf upgrade (t-x-takp-r status="true"), then switch this
    // connection to 0xbf-framed TakMessage for every subsequent read and write.
    // iTAK *requires* the upgrade — it loops/reconnects if we decline — so XML
    // is only the negotiation prelude. The _protobuf flip happens while still
    // holding the write lock, right after the response goes out, so the read
    // loop and the fan-out writer both cross over atomically with the client.
    private async Task AcceptProtobufAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await WriteLockedAsync(Encoding.UTF8.GetBytes(TakNegotiation.BuildVersionResponse(DateTimeOffset.UtcNow, true)), ct);
            _protobuf = true;
            logger.LogInformation("{Source} upgraded to TAK protocol v1 (protobuf)", sourceId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // <auth><cot username=".." password=".." uid=".."/></auth> — verified against
    // the Identity context (same credentials as the web login). When requireAuth
    // is on, a failed verification closes the connection; otherwise the result is
    // recorded and logged but the stream continues (cert-authenticated TLS
    // clients never send <auth>).
    private async Task<bool> HandleAuthAsync(string frame, CancellationToken ct)
    {
        try
        {
            var start = frame.IndexOf("<auth", StringComparison.Ordinal);
            if (start < 0)
            {
                return true;
            }

            var cot = XElement.Parse(frame[start..]).Element("cot");
            var username = (string?)cot?.Attribute("username");
            var password = (string?)cot?.Attribute("password");
            var uid = (string?)cot?.Attribute("uid");

            if (authVerifier is null || username is null || password is null)
            {
                logger.LogInformation("{Source} auth as user={User} uid={Uid} (unverified)", sourceId, username ?? "?", uid ?? "?");
                return !requireAuth;
            }

            _authenticated = await authVerifier.VerifyAsync(username, password, ct);
            logger.LogInformation("{Source} auth as user={User} uid={Uid} verified={Ok}",
                sourceId, username, uid ?? "?", _authenticated);

            // The auth frame carries the user→device pair; persist it so the
            // EUD roster knows its owner (OTS binds eud.user_id here too).
            if (_authenticated && uid is not null && bindingRecorder is not null)
            {
                try
                {
                    await bindingRecorder.RecordUserEudAsync(username, uid, ct, remoteIp);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "{Source} failed to record user-EUD binding", sourceId);
                }
            }

            return _authenticated || !requireAuth;
        }
        catch (System.Xml.XmlException)
        {
            return !requireAuth; // malformed auth
        }
    }

    // Spec-mandated once-a-minute TakProtocolSupport re-broadcast until the
    // connection upgrades to protobuf (or closes). Harmless for clients that
    // upgraded on the first announcement.
    private async Task ReannounceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!_protobuf && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                if (!_protobuf)
                {
                    await SendXmlAsync(TakNegotiation.BuildVersionSupport(DateTimeOffset.UtcNow), ct);
                    logger.LogDebug("{Source} re-announced TAK protocol support", sourceId);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // connection closed — loop ends
        }
    }

    private async Task FanOutAsync(ICotSubscription subscription, CancellationToken ct)
    {
        try
        {
            await foreach (var envelope in subscription.ReadAllAsync(ct))
            {
                if (envelope.SourceId == sourceId)
                {
                    continue; // never echo a client its own event
                }

                if (IsAddressedElsewhere(envelope.Event))
                {
                    continue; // Marti <dest> addressed to another contact
                }

                // A <dest>-addressed event reached here only because it targets
                // THIS connection (IsAddressedElsewhere let it through) — direct
                // messages bypass channel scoping and reach the addressee
                // regardless of channel membership, as on a real TAK server.
                // Only un-addressed (broadcast) traffic is channel-gated.
                var addressed = ParseDests(envelope.Event).Count > 0;
                if (!addressed && channelRouting is not null
                    && !channelRouting.Reaches(envelope.OutChannels, identity, _selfUid))
                {
                    continue;
                }

                // Focus-area EGRESS gate: while the focus-area plugin is active,
                // a positioned event lying OUTSIDE every focus area is not
                // transmitted to this TAK client. The shared predicate
                // (FocusAreaState.ShouldDeliver — also used by the web SignalR
                // broadcaster and the recent-CoT backfill) exempts chat,
                // control traffic, positionless events, and — unless the
                // plugin's "apply to EUDs" option is on — presence reports, so
                // team members stay visible outside the area. One extra
                // exemption here: <dest>-addressed events reach their
                // addressee regardless of position, exactly like the channel
                // bypass above (addressed == true skips this gate).
                if (!addressed && focusArea is not null && !focusArea.ShouldDeliver(envelope.Event))
                {
                    logger.LogDebug("{Source} focus-area gate dropped {Type} {Uid}",
                        sourceId, envelope.Event.Type, envelope.Event.Uid);
                    continue;
                }

                var bytes = _protobuf
                    ? TakFraming.FrameStreaming(codec.EncodeTakMessage(envelope.Event))
                    : Encoding.UTF8.GetBytes(envelope.Event.RawXml);

                logger.LogInformation("{Source} [pb] out {Fmt} {Type} {Uid} ({Bytes}B)", sourceId,
                    _protobuf ? "pb" : "xml", envelope.Event.Type, envelope.Event.Uid, bytes.Length);

                await _writeLock.WaitAsync(ct);
                try
                {
                    await WriteLockedAsync(bytes, ct);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // writer stops when the connection closes
        }
    }

    // Write already-framed bytes (e.g. an echoed protobuf ping) under the lock.
    private async Task SendRawAsync(byte[] bytes, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await WriteLockedAsync(bytes, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SendXmlAsync(string xml, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(xml);
        await _writeLock.WaitAsync(ct);
        try
        {
            await WriteLockedAsync(bytes, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteLockedAsync(byte[] bytes, CancellationToken ct)
    {
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Index just past the earliest <c>&lt;/event&gt;</c> or <c>&lt;/auth&gt;</c>, or -1.</summary>
    private int FindXmlFrameEnd(out bool isAuth)
    {
        var eventAt = IndexOf(EventEnd);
        var authAt = IndexOf(AuthEnd);

        isAuth = authAt >= 0 && (eventAt < 0 || authAt < eventAt);
        if (isAuth)
        {
            return authAt + AuthEnd.Length;
        }

        return eventAt >= 0 ? eventAt + EventEnd.Length : -1;
    }

    private int IndexOf(byte[] pattern)
    {
        for (var i = 0; i + pattern.Length <= _buffer.Count; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (_buffer[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsControlType(string type) =>
        type.StartsWith("t-x-takp", StringComparison.Ordinal) ||
        type.StartsWith("t-x-c-t", StringComparison.Ordinal);

    /// <summary>
    /// A usable WGS84 position: inside valid bounds and not the 0/0 placeholder
    /// that positionless events (chat, control, mission notices) ride on.
    /// </summary>
}
