using FrostTak.Application.Options;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// A standing channel→mission feed rule: live objects whose frames match the
/// rule are auto-added to the mission as (tracked) items. This is how a whole
/// filtered slice of a feed — "AIS ships named COAST*" — lands in a mission
/// without hand-picking, and keeps moving via the mission tracker.
/// </summary>
public sealed record MissionFeedRule(
    string Id,
    string MissionName,
    string? Channel,       // sender OUT channel; null/empty = any, "__ANON__" = ungrouped too
    string? TypePrefix,    // CoT type prefix (e.g. "a-n-S"); null = any atom
    string? CallsignGlob,  // e.g. "AIS-*"; null = any callsign
    int MaxItems,          // cap on items in the mission before the rule stops adding
    DateTimeOffset CreatedAt);

public sealed class MissionFeedService(FtTakOptions options)
{
    private readonly JsonFileRepository<MissionFeedRule> _rules =
        new(Path.Combine(options.DataDir, "missions", "feeds.json"));

    public IReadOnlyList<MissionFeedRule> List() => _rules.List();

    public IReadOnlyList<MissionFeedRule> For(string missionName) =>
        _rules.List()
            .Where(r => string.Equals(r.MissionName, missionName, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public void Add(MissionFeedRule rule) => _rules.Add(rule);

    public bool Remove(string id) => _rules.Remove(r => r.Id == id);
}
