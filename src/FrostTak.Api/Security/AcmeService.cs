using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Certes;
using Certes.Acme;
using FrostTak.Application.Options;

namespace FrostTak.Api.Security;

/// <summary>
/// Built-in ACME client: when the public-cert mode is <c>acme</c>, this service
/// obtains a Let's Encrypt certificate for the configured domain and renews it
/// automatically when less than 30 days remain. Validation is HTTP-01 — the CA
/// fetches <c>http://{domain}/.well-known/acme-challenge/…</c> on port 80, so
/// that path must reach this server's HTTP port (publish 80, or have a fronting
/// proxy forward the path). Issued PEMs land in <c>{DataDir}/public-cert/</c>
/// and the enrollment endpoint serves them after a restart, exactly like an
/// uploaded pair. The account key persists, so renewals reuse the registration.
/// </summary>
public sealed class AcmeService(FtTakOptions options, ILogger<AcmeService> logger, IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly TimeSpan RenewWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

    private readonly Channel<bool> _kick = Channel.CreateBounded<bool>(1);

    /// <summary>Live HTTP-01 tokens the challenge endpoint serves.</summary>
    public ConcurrentDictionary<string, string> Challenges { get; } = new();

    public string? LastError { get; private set; }

    public DateTimeOffset? LastRunAt { get; private set; }

    public DateTimeOffset? CertNotAfter { get; private set; }

    public bool InProgress { get; private set; }

    /// <summary>True once a new certificate was written and awaits a restart.</summary>
    public bool RestartPending { get; private set; }

    /// <summary>Request an immediate check/issuance (admin "Issue now").</summary>
    public void Kick() => _kick.Writer.TryWrite(true);

    private string CertDir => Path.Combine(options.DataDir, "public-cert");
    private string CertPath => Path.Combine(CertDir, "acme-fullchain.pem");
    private string KeyPath => Path.Combine(CertDir, "acme-privkey.pem");
    private string AccountPath => Path.Combine(CertDir, "acme-account.pem");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        RefreshExpiry();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (ShouldRun())
                {
                    InProgress = true;
                    LastRunAt = DateTimeOffset.UtcNow;
                    await IssueAsync(stoppingToken);
                    LastError = null;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                logger.LogWarning(ex, "ACME issuance failed");
            }
            finally
            {
                InProgress = false;
                Challenges.Clear();
            }

            // Sleep until the next periodic check or an admin kick.
            using var timer = new CancellationTokenSource(CheckInterval);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timer.Token);
            try
            {
                await _kick.Reader.ReadAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // periodic wake
            }
        }
    }

    private bool ShouldRun()
    {
        var cert = options.PublicCert;
        if (cert.EffectiveMode != "acme" || string.IsNullOrWhiteSpace(cert.AcmeDomain) || !cert.AcmeTermsAccepted)
        {
            return false;
        }

        RefreshExpiry();
        if (CertNotAfter is { } expiry && expiry - DateTimeOffset.UtcNow > RenewWindow && DomainMatches())
        {
            return false; // current cert is fine
        }

        return true;
    }

    private bool DomainMatches()
    {
        try
        {
            using var parsed = X509Certificate2.CreateFromPemFile(CertPath, KeyPath);
            return parsed.GetNameInfo(X509NameType.DnsName, false)
                .Equals(options.PublicCert.AcmeDomain.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void RefreshExpiry()
    {
        try
        {
            if (File.Exists(CertPath) && File.Exists(KeyPath))
            {
                using var parsed = X509Certificate2.CreateFromPemFile(CertPath, KeyPath);
                CertNotAfter = parsed.NotAfter;
                return;
            }
        }
        catch (Exception)
        {
            // fall through
        }

        CertNotAfter = null;
    }

    private async Task IssueAsync(CancellationToken ct)
    {
        var domain = options.PublicCert.AcmeDomain.Trim();
        var directory = new Uri(string.IsNullOrWhiteSpace(options.PublicCert.AcmeDirectoryUrl)
            ? "https://acme-v02.api.letsencrypt.org/directory"
            : options.PublicCert.AcmeDirectoryUrl);
        logger.LogInformation("ACME: ordering certificate for {Domain} from {Directory}", domain, directory);
        Directory.CreateDirectory(CertDir);

        AcmeContext acme;
        if (File.Exists(AccountPath))
        {
            acme = new AcmeContext(directory, KeyFactory.FromPem(await File.ReadAllTextAsync(AccountPath, ct)));
            await acme.Account(); // verifies the stored key still maps to an account
        }
        else
        {
            acme = new AcmeContext(directory);
            await acme.NewAccount(options.PublicCert.AcmeEmail.Trim(), termsOfServiceAgreed: true);
            await File.WriteAllTextAsync(AccountPath, acme.AccountKey.ToPem(), ct);
        }

        var order = await acme.NewOrder([domain]);
        foreach (var authzContext in await order.Authorizations())
        {
            var http = await authzContext.Http()
                ?? throw new InvalidOperationException("the CA offered no HTTP-01 challenge");
            Challenges[http.Token] = http.KeyAuthz;
            await http.Validate();

            // Poll the authorization until the CA settles it.
            for (var attempt = 0; ; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                var authz = await authzContext.Resource();
                if (authz.Status == Certes.Acme.Resource.AuthorizationStatus.Valid)
                {
                    break;
                }

                if (authz.Status == Certes.Acme.Resource.AuthorizationStatus.Invalid)
                {
                    var detail = authz.Challenges?
                        .Select(c => c.Error?.Detail)
                        .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
                    throw new InvalidOperationException(
                        $"challenge failed — {detail ?? "the CA could not reach http://" + domain + "/.well-known/acme-challenge/ (port 80 must route to this server)"}");
                }

                if (attempt >= 40)
                {
                    throw new TimeoutException("the CA did not settle the challenge in time");
                }
            }
        }

        var certKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
        var cert = await order.Generate(new CsrInfo(), certKey);

        await File.WriteAllTextAsync(CertPath + ".tmp", cert.ToPem(), ct);
        await File.WriteAllTextAsync(KeyPath + ".tmp", certKey.ToPem(), ct);
        File.Move(CertPath + ".tmp", CertPath, overwrite: true);
        File.Move(KeyPath + ".tmp", KeyPath, overwrite: true);

        options.PublicCert.CertPemFile = CertPath;
        options.PublicCert.KeyPemFile = KeyPath;
        PersistPublicCert();
        RefreshExpiry();
        RestartPending = true;
        logger.LogInformation("ACME: issued certificate for {Domain}, expires {Expiry:u} — restarting to serve it",
            domain, CertNotAfter);

        // Auto-restart to serve the fresh cert: a clean exit IS a reload — the
        // container runs restart:unless-stopped, so docker brings the server
        // straight back presenting the new certificate (enrollment + web).
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            lifetime.StopApplication();
        });
    }

    private void PersistPublicCert()
    {
        try
        {
            var path = Path.Combine(options.DataDir, "settings.json");
            JsonObject root = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing
                ? existing
                : [];
            if (root[FtTakOptions.SectionName] is not JsonObject section)
            {
                section = [];
                root[FtTakOptions.SectionName] = section;
            }

            section["PublicCert"] = JsonSerializer.SerializeToNode(options.PublicCert);
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not persist ACME certificate paths");
        }
    }
}
