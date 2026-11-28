using System.Xml.Linq;
using FrostTak.Application.Messaging;
using FrostTak.Domain.Cot;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// Keeps mission items ALIVE: when a live feed updates an object that is a
/// mission item (an AIS ship added to a mission, a tracked EUD, …), the fresh
/// event is re-addressed to that mission's subscribers, so the item MOVES on
/// every subscribed client — including ones that can't see the source channel.
/// Per-item throttled (a 13 msg/s AIS lane must not become 13 msg/s per
/// subscriber); the uid→missions index refreshes from the mission store every
/// few seconds, so adds/removes take effect without restart.
/// </summary>
public sealed class MissionTrackerService(
    ICotBroker broker,
    MissionDataService missionData,
    MissionFeedService feeds,
    Application.Admin.IAdminStore<Domain.Missions.Mission> missions,
    Application.Ports.ICotStore cotStore,
    Application.Abstractions.ISystemClock clock,
    ILogger<MissionTrackerService> logger)
    : BackgroundService
{
    /// <summary>Envelope source for re-published events (loop guard).</summary>
    public const string SourceId = "server:mission-track";

    private static readonly TimeSpan Throttle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IndexTtl = TimeSpan.FromSeconds(5);

    private Dictionary<string, List<string>> _missionsByUid = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<MissionFeedRule> _rules = [];
    private IReadOnlyList<Domain.Missions.Mission> _missionList = [];
    private DateTime _indexAt = DateTime.MinValue;
    private readonly Dictionary<(string Mission, string Uid), DateTime> _lastSent = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = broker.Subscribe();
        logger.LogInformation(
            "Mission tracker started — items follow their live source ({Throttle:0}s per-item throttle)",
            Throttle.TotalSeconds);

        await foreach (var env in sub.ReadAllAsync(stoppingToken))
        {
            try
            {
                await HandleAsync(env, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Mission tracker failed on a frame");
            }
        }
    }

    private async Task HandleAsync(CotEnvelope env, CancellationToken ct)
    {
        if (env.SourceId == SourceId)
        {
            return; // our own re-publish
        }

        var evt = env.Event;
        if (!evt.Type.StartsWith("a-", StringComparison.Ordinal))
        {
            return; // only location-bearing atoms move mission items
        }

        await RefreshIndexAsync(ct);
        await ApplyFeedRulesAsync(env, ct);
        if (!_missionsByUid.TryGetValue(evt.Uid, out var itemMissions))
        {
            return;
        }

        foreach (var mission in itemMissions)
        {
            var key = (mission, evt.Uid);
            var now = DateTime.UtcNow;
            if (_lastSent.TryGetValue(key, out var last) && now - last < Throttle)
            {
                continue;
            }

            _lastSent[key] = now;

            var xml = WithMissionDest(evt.RawXml, mission);
            if (xml is not null && CotXmlParser.TryParse(xml) is { } retargeted)
            {
                await broker.PublishAsync(new CotEnvelope(retargeted, SourceId), ct);
            }
        }
    }

    private async Task RefreshIndexAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _indexAt < IndexTtl)
        {
            return;
        }

        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in missionData.AllUids())
        {
            if (!map.TryGetValue(e.Uid, out var list))
            {
                map[e.Uid] = list = [];
            }

            list.Add(e.MissionName);
        }

        _missionsByUid = map;
        _rules = feeds.List();
        _missionList = _rules.Count > 0 ? await missions.ListAsync(ct) : [];
        _indexAt = DateTime.UtcNow;
    }

    // Standing channel→mission rules: a matching live frame auto-adds the
    // object as a (tracked) mission item, journalled + announced exactly like
    // a manual add; MaxItems caps runaway rules (a wide bbox-less AIS rule).
    private async Task ApplyFeedRulesAsync(CotEnvelope env, CancellationToken ct)
    {
        if (_rules.Count == 0)
        {
            return;
        }

        var evt = env.Event;
        foreach (var rule in _rules)
        {
            if (rule.TypePrefix is not null && !evt.Type.StartsWith(rule.TypePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!ChannelMatches(env.OutChannels, rule.Channel) || !GlobMatches(evt.Callsign, rule.CallsignGlob))
            {
                continue;
            }

            if (_missionsByUid.TryGetValue(evt.Uid, out var existing) &&
                existing.Contains(rule.MissionName, StringComparer.OrdinalIgnoreCase))
            {
                continue; // already an item of this mission
            }

            if (missionData.UidsFor(rule.MissionName).Count >= rule.MaxItems)
            {
                continue;
            }

            var mission = _missionList.FirstOrDefault(m =>
                string.Equals(m.Name, rule.MissionName, StringComparison.OrdinalIgnoreCase));
            if (mission is null)
            {
                continue; // rule outlived its mission
            }

            if (!missionData.AddUid(mission.Name, evt.Uid, clock.UtcNow, $"feed:{rule.Id[..8]}"))
            {
                continue;
            }

            missionData.RecordChange(new MissionChangeEntry(
                "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, "feed", evt.Uid, null));
            await MissionChangeBroadcaster.PushAsync(broker, cotStore, clock, mission, "ADD_CONTENT", evt.Uid, "feed", ct);

            // Track immediately — don't wait for the next index refresh.
            if (!_missionsByUid.TryGetValue(evt.Uid, out var list))
            {
                _missionsByUid[evt.Uid] = list = [];
            }

            list.Add(mission.Name);
            logger.LogInformation("Feed rule {Rule} added {Uid} ({Callsign}) → mission {Mission}",
                rule.Id[..8], evt.Uid, evt.Callsign ?? "-", mission.Name);
        }
    }

    private static bool ChannelMatches(IReadOnlyCollection<string>? senderOut, string? ruleChannel)
    {
        // EMPTY (not null) = the sender muted every publish channel on their
        // device: their traffic matches no rule until they re-select one.
        if (senderOut is { Count: 0 })
        {
            return false;
        }

        if (string.IsNullOrEmpty(ruleChannel))
        {
            return true; // any channel
        }

        if (senderOut is null)
        {
            return string.Equals(ruleChannel, "__ANON__", StringComparison.OrdinalIgnoreCase);
        }

        return senderOut.Contains(ruleChannel, StringComparer.OrdinalIgnoreCase);
    }

    private static bool GlobMatches(string? callsign, string? glob)
    {
        if (string.IsNullOrEmpty(glob))
        {
            return true;
        }

        if (string.IsNullOrEmpty(callsign))
        {
            return false;
        }

        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(glob).Replace("\\*", ".*") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(
            callsign, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    // Re-address a live event to a mission's subscribers (replacing any
    // original marti block — the source routing already happened).
    private static string? WithMissionDest(string rawXml, string mission)
    {
        try
        {
            var evtEl = XElement.Parse(rawXml);
            var detail = evtEl.Element("detail");
            if (detail is null)
            {
                detail = new XElement("detail");
                evtEl.Add(detail);
            }

            detail.Element("marti")?.Remove();
            detail.Add(new XElement("marti", new XElement("dest", new XAttribute("mission", mission))));
            return evtEl.ToString(SaveOptions.DisableFormatting);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
