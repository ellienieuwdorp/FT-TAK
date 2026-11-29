using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using FrostTak.Api.Transports;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// The mTLS CoT streaming listener (TAK default port 8089). Wraps each accepted
/// connection in TLS with the dev CA's server certificate, requests a client
/// certificate (mutual TLS), then runs the identical <see cref="CotStreamConnection"/>
/// protocol as the plaintext listener. Full client-cert chain validation against
/// the enrollment CA lands in Phase 2; for now any presented cert is accepted and
/// its CN logged.
/// </summary>
public sealed class TakTlsListenerService(
    ICommandHandler<IngestCotCommand, IngestResult> ingest,
    ICotBroker broker,
    ITakProtocolCodec codec,
    DevCertificateAuthority ca,
    FrostTak.Api.Security.NetworkPolicy networkPolicy,
    FtTakOptions options,
    FrostTak.Api.Transports.IConnectionRegistry registry,
    FrostTak.Api.Security.ICertificateRevocationService revocation,
    FrostTak.Application.Ports.IAuthVerifier authVerifier,
    FrostTak.Application.Ports.IEudBindingRecorder bindingRecorder,
    FrostTak.Api.Security.IMissionRouting missionRouting,
    FrostTak.Api.Security.IChannelRouting channelRouting,
    FrostTak.Api.Security.IEudOwnership ownership,
    FocusAreaState focusArea,
    FrostTak.Api.Events.AuditLog audit,
    ILogger<TakTlsListenerService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Tls.Enabled)
        {
            logger.LogInformation("TLS CoT listener disabled");
            return;
        }

        ca.EnsureCreated();

        var listener = new TcpListener(IPAddress.Any, options.Tls.Port);
        listener.Start();
        logger.LogInformation("TLS CoT listener on :{Port} (mTLS, client cert {Req})",
            options.Tls.Port, options.Tls.RequireClientCertificate ? "required" : "optional");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                if (!networkPolicy.Allows(FrostTak.Api.Security.NetworkPolicy.CotTls,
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
        var sourceId = $"tls:{remote}:{Guid.NewGuid():N}";
        SslStream? ssl = null;
        string? connectedCn = null; // set once the handshake completes → audited
        try
        {
            using (client)
            {
                client.NoDelay = true;
                ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, RejectRevokedClientCertificate);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    // Full chain (leaf + CA), not just the leaf — strict clients
                    // flag a bare leaf as "unable to validate trust store".
                    // Always the dev CA cert; the public (Let's Encrypt) cert is
                    // presented only on the enrollment endpoint.
                    ServerCertificateContext = ca.ServerCertificateContext,
                    ClientCertificateRequired = options.Tls.RequireClientCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, stoppingToken);

                var clientCert = ssl.RemoteCertificate as X509Certificate2;
                var cn = clientCert?.GetNameInfo(X509NameType.SimpleName, false);
                logger.LogInformation("TLS client connected {Source} cn={Cn}", sourceId, cn ?? "(none)");
                connectedCn = cn ?? "(no cert)";
                audit.Record(connectedCn, "eud.connect", remote, $"mTLS CoT :{options.Tls.Port}", remoteIp);

                // Per-connection cancellation so a revoke/delete can force-close this
                // exact session; registered with the client-cert serial + CN.
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                using var registration = registry.Register(sourceId, clientCert?.SerialNumber, cn, cts, remoteIp);

                // mTLS: the client certificate is the identity — <auth> frames are
                // still verified when sent, but never required. The cert CN is the
                // channel-routing identity (the user whose channel subscriptions
                // this connection inherits).
                // The cert serial travels with the connection so the first
                // presence report can bind (serial, CN) → device uid.
                var connection = new CotStreamConnection(
                    ssl, sourceId, ingest, broker, codec, logger, options.Tls.EnableProtobuf,
                    authVerifier, requireAuth: false, missionRouting, channelRouting, identity: cn,
                    bindingRecorder: bindingRecorder, certSerial: clientCert?.SerialNumber,
                    certNotBefore: clientCert is null ? null : new DateTimeOffset(clientCert.NotBefore.ToUniversalTime()),
                    certNotAfter: clientCert is null ? null : new DateTimeOffset(clientCert.NotAfter.ToUniversalTime()),
                    ownership: ownership, focusArea: focusArea, remoteIp: remoteIp);
                await connection.RunAsync(cts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or AuthenticationException)
        {
            logger.LogDebug("TLS connection ended {Source}: {Message}", sourceId, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TLS connection error {Source}", sourceId);
        }
        finally
        {
            if (ssl is not null)
            {
                await ssl.DisposeAsync();
            }

            logger.LogInformation("TLS client disconnected {Source}", sourceId);
            if (connectedCn is not null)
            {
                audit.Record(connectedCn, "eud.disconnect", remote, $"mTLS CoT :{options.Tls.Port}", remoteIp);
            }
        }
    }

    // Accept any non-revoked client cert (full chain validation against the
    // enrollment CA is a later pass). A revoked serial is rejected at the
    // handshake, so a revoked device cannot (re)connect.
    private bool RejectRevokedClientCertificate(
        object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var serial = (certificate as X509Certificate2)?.SerialNumber;
        if (revocation.IsRevoked(serial))
        {
            logger.LogWarning("Rejected revoked client certificate serial={Serial}", serial);
            return false;
        }

        return true;
    }
}
