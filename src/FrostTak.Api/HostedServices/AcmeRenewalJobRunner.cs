using FrostTak.Api.Security;
using FrostTak.Application.Options;
using FrostTak.Domain.Jobs;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// Scheduled ACME certificate renewal. When the public-cert mode is
/// <c>acme</c> and the issued certificate is within <c>ParamDays</c> (default
/// 30) of expiry, kick the <see cref="AcmeService"/> to re-order. Harmless when
/// due nothing — the job reports why it skipped.
/// </summary>
public sealed class AcmeRenewalJobRunner(AcmeService acme, FtTakOptions options) : IScheduledJobRunner
{
    public string Kind => "acme_renew";

    public Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        if (!string.Equals(options.PublicCert.Mode, "acme", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult("skipped — public-cert mode is not acme");
        }

        if (acme.InProgress)
        {
            return Task.FromResult("skipped — an ACME order is already in progress");
        }

        var days = Math.Max(1, job.ParamDays ?? 30);
        var notAfter = acme.CertNotAfter;
        if (notAfter is { } exp && exp - DateTimeOffset.UtcNow > TimeSpan.FromDays(days))
        {
            return Task.FromResult($"not due — cert valid until {exp:yyyy-MM-dd} (renews within {days}d of expiry)");
        }

        // Renew at night (02:00–05:00 UTC): a successful issue auto-restarts the
        // server, so keep that out of operational hours — unless expiry is close
        // (<7 days), when renewing immediately beats waiting for the window.
        var hour = DateTimeOffset.UtcNow.Hour;
        var urgent = notAfter is { } e2 && e2 - DateTimeOffset.UtcNow < TimeSpan.FromDays(7);
        if (!urgent && hour is < 2 or >= 5)
        {
            return Task.FromResult("due, waiting for the night window (02:00–05:00 UTC; auto-restart follows issue)");
        }

        acme.Kick();
        return Task.FromResult(notAfter is { } e
            ? $"renewal kicked — cert expires {e:yyyy-MM-dd}" + (acme.LastError is { } err ? $"; last error: {err}" : "")
            : "renewal kicked — no current cert expiry known");
    }
}
