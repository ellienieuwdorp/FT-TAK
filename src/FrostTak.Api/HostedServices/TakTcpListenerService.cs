using System.Net;
using System.Net.Sockets;
using FrostTak.Api.Transports;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// The plaintext CoT streaming listener (TAK default port 8087) — the front door
/// for TAK clients that connect without TLS. Each accepted socket is handed to a
/// <see cref="CotStreamConnection"/>, which runs the full streaming protocol
/// (XML framing, keep-alive, protobuf negotiation, fan-out). The mTLS variant on
/// :8089 reuses the exact same connection core.
/// </summary>
public sealed class TakTcpListenerService(
    ICommandHandler<IngestCotCommand, IngestResult> ingest,
    ICotBroker broker,
    ITakProtocolCodec codec,
    FrostTak.Api.Security.NetworkPolicy networkPolicy,
    FtTakOptions options,
    FrostTak.Api.Transports.IConnectionRegistry registry,
    FrostTak.Application.Ports.IAuthVerifier authVerifier,
    FrostTak.Application.Ports.IEudBindingRecorder bindingRecorder,
    FrostTak.Api.Security.IMissionRouting missionRouting,
    FrostTak.Api.Security.IChannelRouting channelRouting,
    FocusAreaState focusArea,
    FrostTak.Api.Events.AuditLog audit,
    ILogger<TakTcpListenerService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Tcp.Enabled)
        {
            logger.LogInformation("TCP CoT listener disabled");
            return;
        }

        var listener = new TcpListener(IPAddress.Any, options.Tcp.Port);
        listener.Start();
        logger.LogInformation("TCP CoT listener on :{Port}", options.Tcp.Port);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                if (!networkPolicy.Allows(FrostTak.Api.Security.NetworkPolicy.CotTcp,
                        (client.Client.RemoteEndPoint as IPEndPoint)?.Address))
                {
                    client.Close();
                    continue;
                }

                _ = HandleConnectionAsync(client, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken stoppingToken)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "(unknown)";
        var remoteIp = Security.ClientIp.FromAddress((client.Client.RemoteEndPoint as IPEndPoint)?.Address);
        var sourceId = $"tcp:{remote}:{Guid.NewGuid():N}";
        logger.LogInformation("Client connected {Source}", sourceId);
        // Plaintext carries no cert identity — audit by endpoint; an <auth>
        // username (if any) is verified later inside the stream.
        audit.Record("(tcp client)", "eud.connect", remote, $"plain CoT :{options.Tcp.Port}", remoteIp);
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                using var registration = registry.Register(sourceId, null, null, cts, remoteIp);
                // identity stays null on plaintext; <auth> records the EUD
                // binding but does not re-key routing — the connection keeps
                // routing as __ANON__.
                var connection = new CotStreamConnection(
                    client.GetStream(), sourceId, ingest, broker, codec, logger, options.Tcp.EnableProtobuf,
                    authVerifier, options.Tcp.RequireAuth, missionRouting, channelRouting, identity: null,
                    bindingRecorder: bindingRecorder, focusArea: focusArea, remoteIp: remoteIp);
                await connection.RunAsync(cts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
        {
            // client dropped — normal
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Connection error {Source}", sourceId);
        }
        finally
        {
            logger.LogInformation("Client disconnected {Source}", sourceId);
            audit.Record("(tcp client)", "eud.disconnect", remote, $"plain CoT :{options.Tcp.Port}", remoteIp);
        }
    }
}
