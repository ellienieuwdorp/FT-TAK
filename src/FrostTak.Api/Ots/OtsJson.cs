using System.Globalization;
using System.Text.Json;

namespace FrostTak.Api.Ots;

/// <summary>
/// Response helpers for the OTS-compat surface. OTS bodies are built as
/// string-keyed dictionaries — dictionary keys bypass the default camelCase
/// policy, so the exact OTS key names go out verbatim.
/// </summary>
public static class OtsJson
{
    // Werkzeug's default 404 page: Flask-SQLAlchemy pagination aborts with
    // text/html, never the JSON envelope.
    private const string NotFoundBody =
        "<!doctype html>\n<html lang=en>\n<title>404 Not Found</title>\n<h1>Not Found</h1>\n"
        + "<p>The requested URL was not found on the server. If you entered the URL manually please check your spelling and try again.</p>\n";

    /// <summary>RFC-1123 HTTP date (<c>Thu, 27 Nov 2025 08:01:02 GMT</c>) or null.</summary>
    public static string? HttpDate(DateTimeOffset? dt) =>
        dt is null ? null : dt.Value.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture);

    /// <summary>
    /// OTS iso8601_string_from_datetime: strftime("%f")[:-2] truncates to exactly
    /// FOUR fractional digits + literal "Z" (<c>2025-11-27T07:59:10.1234Z</c>).
    /// Used by EUD.to_json / Certificate.to_json, NOT the serialize() HTTP dates.
    /// </summary>
    public static string? Iso8601Z(DateTimeOffset? dt) =>
        dt is null ? null : dt.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffff", CultureInfo.InvariantCulture) + "Z";

    /// <summary>Flask-Security envelope: <c>{"meta":{"code":N},"response":...}</c> at status N.</summary>
    public static IResult Envelope(int code, object payload) =>
        Results.Json(new Dictionary<string, object?>
        {
            ["meta"] = new Dictionary<string, object?> { ["code"] = code },
            ["response"] = payload,
        }, statusCode: code);

    public static IResult Unauthenticated() =>
        Envelope(401, new Dictionary<string, object?>
        {
            ["errors"] = new List<object?> { "You must sign in to view this resource." },
        });

    public static IResult Forbidden() =>
        Envelope(403, new Dictionary<string, object?>
        {
            ["errors"] = new List<object?> { "You do not have permission to view this resource." },
        });

    public static IResult SuccessError(int status, string error) =>
        Results.Json(new Dictionary<string, object?> { ["success"] = false, ["error"] = error }, statusCode: status);

    public static IResult SuccessTrue(int status = 200) =>
        Results.Json(new Dictionary<string, object?> { ["success"] = true }, statusCode: status);

    public static IResult NotFoundHtml() =>
        Results.Content(NotFoundBody, "text/html; charset=utf-8", statusCode: 404);

    /// <summary>
    /// The OTS paginate() contract over an in-memory row list: <c>page</c>
    /// (default 1) / <c>per_page</c> (default 10) query params; identical row
    /// dicts are dropped from <c>results</c> while <c>total</c> keeps the raw
    /// count. An empty page other than page 1 (and page/per_page &lt; 1) is
    /// Flask-SQLAlchemy's HTML 404; zero rows on page 1 is a 200 with
    /// <c>total_pages</c> 0.
    /// </summary>
    public static IResult Paginate(HttpContext ctx, IReadOnlyList<Dictionary<string, object?>> rows)
    {
        // Flask parity: request.args.get() takes the FIRST value of a repeated
        // param, and a present-but-empty value is int("") → ValueError → 400.
        var pageVals = ctx.Request.Query["page"];
        var perPageVals = ctx.Request.Query["per_page"];
        var pageRaw = pageVals.Count > 0 ? pageVals[0] : null;
        var perPageRaw = perPageVals.Count > 0 ? perPageVals[0] : null;
        var page = 1;
        var perPage = 10;
        if ((pageRaw is not null && !int.TryParse(pageRaw, out page))
            || (perPageRaw is not null && !int.TryParse(perPageRaw, out perPage)))
        {
            return SuccessError(400, "Invalid page or per_page number");
        }

        if (page < 1 || perPage < 1)
        {
            return NotFoundHtml();
        }

        var total = rows.Count;
        var pageRows = rows.Skip((page - 1) * perPage).Take(perPage).ToList();
        if (pageRows.Count == 0 && page != 1)
        {
            return NotFoundHtml();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<object?>();
        foreach (var row in pageRows)
        {
            if (seen.Add(JsonSerializer.Serialize(row)))
            {
                results.Add(row);
            }
        }

        return Results.Json(new Dictionary<string, object?>
        {
            ["results"] = results,
            ["total_pages"] = (int)Math.Ceiling(total / (double)perPage),
            ["current_page"] = page,
            ["per_page"] = perPage,
            ["total"] = total,
        });
    }
}
