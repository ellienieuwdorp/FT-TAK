using System.Text.Json;
using FrostTak.Application.Abstractions;

namespace FrostTak.Api;

/// <summary>A published ft-cot-gateway release, for the admin version picker.</summary>
public sealed record GatewayRelease(string Tag, string? Name, DateTimeOffset? PublishedAt, bool Prerelease);

/// <summary>
/// Resolves ft-cot-gateway releases from GitHub for the self-update flow: the
/// latest tag, the list of available tags, and the SHA256 of a given release
/// asset (parsed from the release's <c>SHA256SUMS.txt</c>). Results are cached
/// so an admin page load or a fleet of polling gateways doesn't hammer GitHub's
/// unauthenticated rate limit; every network failure degrades to the last good
/// cache (or null), never an update instruction without a verified checksum.
/// </summary>
public sealed class GatewayReleaseService
{
    // Matches the repo baked into the installer (GatewayEndpoints.InstallScript).
    public const string Repo = "mattronix/ft-cot-gateway";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly ISystemClock _clock;
    private readonly object _gate = new();

    private DateTimeOffset _latestAt;
    private string? _latestTag;
    private DateTimeOffset _listAt;
    private IReadOnlyList<GatewayRelease> _list = [];
    // Release assets are immutable, so checksums are cached per tag forever.
    private readonly Dictionary<string, Dictionary<string, string>> _sums = new(StringComparer.Ordinal);

    public GatewayReleaseService(ISystemClock clock)
    {
        _clock = clock;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // GitHub rejects requests without a User-Agent; the API header pins v3.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("FT-TAK-GatewayUpdater/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>
    /// Clears the latest-tag and release-list caches so the next call refetches
    /// from GitHub immediately, e.g. right after a new tag is published. Does not
    /// touch the per-tag SHA256 cache (release assets are immutable).
    /// </summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _latestTag = null;
            _list = [];
        }
    }

    /// <summary>The newest release tag (e.g. <c>v0.2.0</c>), or null if unknown.</summary>
    public async Task<string?> ResolveLatestAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_latestTag is not null && _clock.UtcNow - _latestAt < CacheTtl)
            {
                return _latestTag;
            }
        }

        try
        {
            using var stream = await _http.GetStreamAsync(
                $"https://api.github.com/repos/{Repo}/releases/latest", ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (!string.IsNullOrWhiteSpace(tag))
            {
                lock (_gate)
                {
                    _latestTag = tag;
                    _latestAt = _clock.UtcNow;
                }
            }
            return tag;
        }
        catch
        {
            lock (_gate)
            {
                return _latestTag; // last good value (or null) — never throw at callers
            }
        }
    }

    /// <summary>Recent releases, newest first, for the admin version picker.</summary>
    public async Task<IReadOnlyList<GatewayRelease>> ListReleasesAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_list.Count > 0 && _clock.UtcNow - _listAt < CacheTtl)
            {
                return _list;
            }
        }

        try
        {
            using var stream = await _http.GetStreamAsync(
                $"https://api.github.com/repos/{Repo}/releases?per_page=30", ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var list = new List<GatewayRelease>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                var tag = el.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                if (string.IsNullOrWhiteSpace(tag))
                {
                    continue;
                }

                var name = el.TryGetProperty("name", out var n) ? n.GetString() : null;
                DateTimeOffset? published = el.TryGetProperty("published_at", out var p)
                    && p.TryGetDateTimeOffset(out var dt) ? dt : null;
                var pre = el.TryGetProperty("prerelease", out var pr) && pr.ValueKind == JsonValueKind.True;
                list.Add(new GatewayRelease(tag, name, published, pre));
            }

            lock (_gate)
            {
                _list = list;
                _listAt = _clock.UtcNow;
            }
            return list;
        }
        catch
        {
            lock (_gate)
            {
                return _list;
            }
        }
    }

    /// <summary>
    /// The SHA256 (lowercase hex) of the named release asset, parsed from the
    /// release's <c>SHA256SUMS.txt</c>, or null if unavailable. Without this the
    /// server emits no update instruction, so a gateway never swaps an unverified
    /// binary.
    /// </summary>
    public async Task<string?> Sha256Async(string tag, string asset, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_sums.TryGetValue(tag, out var cached))
            {
                return cached.TryGetValue(asset, out var s) ? s : null;
            }
        }

        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var text = await _http.GetStringAsync(
                $"https://github.com/{Repo}/releases/download/{tag}/SHA256SUMS.txt", ct);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // "<64-hex>  <filename>" (sha256sum uses two spaces; be lenient).
                var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].Length == 64)
                {
                    parsed[parts[1].Trim()] = parts[0].ToLowerInvariant();
                }
            }

            lock (_gate)
            {
                _sums[tag] = parsed; // cache even an empty parse so it won't retry-storm
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A release with no SHA256SUMS.txt is a PERMANENT negative — cache the
            // empty parse so it's treated like a present-but-empty file instead of
            // re-fetching from GitHub on every poll.
            lock (_gate)
            {
                _sums[tag] = parsed;
            }
            return null;
        }
        catch
        {
            return null; // transient (timeout / 5xx / DNS) — allow a retry next poll
        }

        return parsed.TryGetValue(asset, out var sha) ? sha : null;
    }
}
