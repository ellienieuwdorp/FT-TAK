using Microsoft.Extensions.Logging;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Ports;
using FrostTak.Domain.Cot;

namespace FrostTak.Application.Cot;

/// <summary>
/// Ingest one raw CoT XML document from a source connection.
/// <paramref name="OutChannels"/> are the sender's OUT channels (TAK channels
/// model); null = default <c>__ANON__</c> broadcast.
/// </summary>
public sealed record IngestCotCommand(
    string RawXml,
    string SourceId,
    IReadOnlyCollection<string>? OutChannels = null,
    bool Persist = true)
    : ICommand<IngestResult>;

public sealed record IngestResult(bool Accepted, CotEvent? Event, string? Reason)
{
    public static IngestResult Rejected(string reason) => new(false, null, reason);
}

/// <summary>
/// The write side of the beating heart of the server: parse → persist → update
/// presence → fan out. Each step is isolated behind a port, so the same handler
/// runs identically whether the CoT arrived over TCP, mTLS, UDP, or an HTTP
/// inject endpoint.
/// </summary>
public sealed class IngestCotCommandHandler(
    ICotStore store,
    IPresenceStore presence,
    ICotBroker broker,
    CotIngestFilters filters,
    ILogger<IngestCotCommandHandler> logger)
    : ICommandHandler<IngestCotCommand, IngestResult>
{
    public async Task<IngestResult> HandleAsync(IngestCotCommand command, CancellationToken ct)
    {
        var evt = CotXmlParser.TryParse(command.RawXml);
        if (evt is null)
        {
            logger.LogDebug("Dropped unparseable CoT from {Source}", command.SourceId);
            return IngestResult.Rejected("unparseable or non-event CoT");
        }

        // Keep-alive pings and protocol negotiation are connection plumbing, not
        // SA. Drop them before they pollute the CoT store / marker counts. (The
        // stream transport also handles these, but the inject/UDP paths don't.)
        if (CotType.IsControl(evt.Type))
        {
            return IngestResult.Rejected("control CoT not persisted");
        }

        // Runtime ingest filters (e.g. the Focus Area plugin): a rejecting
        // filter stops the event before it is persisted or fanned out —
        // including the ephemeral Persist=false feeds, which is the whole
        // point for area-filtering AIS/ADS-B traffic.
        if (filters.FirstRejecting(evt, command.SourceId) is { } filteredBy)
        {
            logger.LogDebug("Dropped {Type} {Uid} from {Source}: filtered by {Filter}",
                evt.Type, evt.Uid, command.SourceId, filteredBy);
            return IngestResult.Rejected($"filtered by {filteredBy}");
        }

        // Ephemeral feeds (AIS/ADS-B set Persist=false) broadcast live but are
        // NOT written to the CoT store — they'd otherwise dominate the history
        // (thousands of position reports/min) with no SA value past "now".
        if (command.Persist)
        {
            await store.SaveAsync(evt, command.SourceId, command.OutChannels, ct);
        }

        if (evt.IsPresenceReport)
        {
            await presence.UpsertFromReportAsync(evt, ct);
        }

        await broker.PublishAsync(new CotEnvelope(evt, command.SourceId, command.OutChannels), ct);

        logger.LogDebug("Ingested {Type} {Uid} from {Source}", evt.Type, evt.Uid, command.SourceId);
        return new IngestResult(true, evt, null);
    }
}
