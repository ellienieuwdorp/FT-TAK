using System.Xml.Linq;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Domain.Cot;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.TypedCot;

/// <summary>
/// Subscribes to the CoT fan-out bus and projects the typed events the operator
/// console surfaces separately — CasEvac/MEDEVAC (<c>b-r-f-h-c</c>) and emergency
/// beacons (<c>b-a-*</c>) — into their own stores. Runs off the broker (not the
/// ingest handler) so the write path stays transport-agnostic and the Application
/// layer stays pure. Records are JSON-file backed (no migration), keyed by uid.
/// </summary>
public sealed class TypedCotProjectionService(
    ICotBroker broker,
    FtTakOptions options,
    FrostTak.Application.Abstractions.ISystemClock clock,
    ILogger<TypedCotProjectionService> logger) : BackgroundService
{
    private readonly JsonFileRepository<CasEvacReport> _casevac =
        new(Path.Combine(options.DataDir, "typedcot", "casevac.json"));

    private readonly JsonFileRepository<AlertRecord> _alerts =
        new(Path.Combine(options.DataDir, "typedcot", "alerts.json"));

    public JsonFileRepository<CasEvacReport> CasEvac => _casevac;

    public JsonFileRepository<AlertRecord> Alerts => _alerts;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = broker.Subscribe();
        try
        {
            await foreach (var env in sub.ReadAllAsync(stoppingToken))
            {
                try
                {
                    Project(env.Event);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "typed-CoT projection skipped {Uid}", env.Event.Uid);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private void Project(CotEvent evt)
    {
        // Match OTS: a CasEvac is ANY event carrying a <_medevac_> detail, not
        // just the b-r-f-h-c type — ATAK's exact type varies by version, but the
        // 9-line detail element is the reliable marker.
        var hasMedevac = evt.DetailXml?.Contains("_medevac_", StringComparison.OrdinalIgnoreCase) ?? false;
        if (CotType.IsCasEvac(evt.Type) || hasMedevac)
        {
            ProjectCasEvac(evt);
        }
        else if (CotType.IsAlert(evt.Type))
        {
            ProjectAlert(evt);
        }
    }

    private void ProjectCasEvac(CotEvent evt)
    {
        var detail = ParseDetail(evt);
        var medevac = detail?.Element("_medevac_");
        if (medevac is null)
        {
            return;
        }

        var fields = medevac.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value);
        var zmist = medevac.Element("zMist")?.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value);

        var report = new CasEvacReport(
            evt.Uid,
            SenderUid: detail?.Element("link")?.Attribute("uid")?.Value,
            Callsign: evt.Callsign ?? fields.GetValueOrDefault("title"),
            evt.Point.Lat, evt.Point.Lon,
            evt.Start,
            fields.GetValueOrDefault("title"),
            fields,
            zmist,
            clock.UtcNow);

        _casevac.Remove(c => c.Uid == evt.Uid);
        _casevac.Add(report);
        logger.LogInformation("CasEvac {Uid} ({Title})", evt.Uid, report.Title ?? "medevac");
    }

    private void ProjectAlert(CotEvent evt)
    {
        // b-a-o-can cancels the referenced emergency; other b-a-* raise one.
        var cancel = evt.Type.StartsWith("b-a-o-can", StringComparison.Ordinal);
        _alerts.Remove(a => a.Uid == evt.Uid);
        _alerts.Add(new AlertRecord(
            evt.Uid, evt.Type, evt.Callsign, evt.Point.Lat, evt.Point.Lon,
            Active: !cancel, evt.Time, clock.UtcNow));
        logger.LogInformation("Alert {Uid} {Type} active={Active}", evt.Uid, evt.Type, !cancel);
    }

    private static XElement? ParseDetail(CotEvent evt)
    {
        if (string.IsNullOrEmpty(evt.DetailXml))
        {
            return null;
        }

        try
        {
            return XElement.Parse($"<detail>{evt.DetailXml}</detail>");
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
