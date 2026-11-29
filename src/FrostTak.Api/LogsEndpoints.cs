using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Admin live log tail for the Logs page. Reads the <see cref="InMemoryLogSink"/>
/// ring buffer; the UI polls with ?after=&lt;lastSeq&gt; to stream only new
/// entries. Admin-only — logs can leak internals.
/// </summary>
public static class LogsEndpoints
{
    private const int MaxLimit = 500;

    public static void MapLogsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // GET /api/logs?after=<seq>&limit=<n<=500>&level=<minLevel>&q=<substring>
        //   → { entries: [{ seq, timestamp, level, category, message, exception }], lastSeq }
        // Entries are oldest-first with seq > after, so callers tail with the cursor.
        api.MapGet("/logs", async (
            HttpContext ctx,
            InMemoryLogSink sink,
            IAdminStore<AuthToken> tokens,
            long? after,
            int? limit,
            string? level,
            string? q,
            CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            LogLevel? minLevel = null;
            if (!string.IsNullOrWhiteSpace(level))
            {
                if (!Enum.TryParse<LogLevel>(level, ignoreCase: true, out var parsed))
                {
                    return Results.BadRequest(new { error = $"Unknown level '{level}'." });
                }

                minLevel = parsed;
            }

            var capped = Math.Clamp(limit ?? MaxLimit, 1, MaxLimit);
            var (entries, lastSeq) = sink.Read(after ?? 0, capped, minLevel, q);

            return Results.Ok(new
            {
                entries = entries.Select(e => new
                {
                    seq = e.Seq,
                    timestamp = e.Timestamp,
                    level = e.Level.ToString(),
                    category = e.Category,
                    message = e.Message,
                    exception = e.Exception,
                }),
                lastSeq,
            });
        });
    }

    private static async Task<bool> IsAdminAsync(HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct)
    {
        if (ctx.Items["AuthToken"] is AuthToken stashed)
        {
            return stashed.Role == "administrator";
        }

        var bearer = AuthMiddleware.ExtractBearer(ctx);
        var token = bearer is null ? null : await tokens.GetAsync(bearer, ct);
        return token?.Role == "administrator";
    }
}
