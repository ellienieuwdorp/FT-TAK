using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FrostTak.Application.Admin;
using FrostTak.Domain.Meshtastic;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS Meshtastic surface (/api/meshtastic/*): list/create/delete channels and
/// generate_psk. All routes are plain @auth_required (no role). POST replays
/// the OTS canonicalization pipeline — the submitted URL is never stored;
/// every channel in the set gets its own re-encoded single-channel URL — and
/// its uncaught-exception quirks (415/400/500 Flask HTML pages) byte-for-byte.
/// </summary>
public static class OtsMeshtasticEndpoints
{
    // Werkzeug's default error pages: these OTS routes dereference request.json
    // outside any try block, so some failures surface as Flask HTML, not JSON.
    private const string UnsupportedMediaTypeBody =
        "<!doctype html>\n<html lang=en>\n<title>415 Unsupported Media Type</title>\n<h1>Unsupported Media Type</h1>\n"
        + "<p>Did not attempt to load JSON data because the request Content-Type was not &#39;application/json&#39;.</p>\n";

    private const string BadRequestBody =
        "<!doctype html>\n<html lang=en>\n<title>400 Bad Request</title>\n<h1>Bad Request</h1>\n"
        + "<p>The browser (or proxy) sent a request that this server could not understand.</p>\n";

    private const string InternalServerErrorBody =
        "<!doctype html>\n<html lang=en>\n<title>500 Internal Server Error</title>\n<h1>Internal Server Error</h1>\n"
        + "<p>The server encountered an internal error and was unable to complete your request. Either the server is overloaded or there is an error in the application.</p>\n";

    public static void MapOtsMeshtasticEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/meshtastic");

        api.MapGet("/channel", async (HttpContext ctx, IAdminStore<MeshtasticChannel> store, CancellationToken ct) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            // No explicit order in OTS = SQLite insertion (autoincrement id) order.
            IEnumerable<MeshtasticChannel> channels = (await store.ListAsync(ct)).OrderBy(NumericId);

            // search(): exact equality on the bleach-cleaned param, only when truthy.
            var idFilter = FirstQueryValue(ctx, "id");
            if (idFilter.Length != 0)
            {
                var value = MeshtasticUrl.HtmlEscape(idFilter);
                channels = channels.Where(c => c.Id == value);
            }

            var nameFilter = FirstQueryValue(ctx, "name");
            if (nameFilter.Length != 0)
            {
                var value = MeshtasticUrl.HtmlEscape(nameFilter);
                channels = channels.Where(c => c.Name == value);
            }

            var urlFilter = FirstQueryValue(ctx, "url");
            if (urlFilter.Length != 0)
            {
                var value = MeshtasticUrl.HtmlEscape(urlFilter);
                channels = channels.Where(c => c.Url == value);
            }

            var sortBy = FirstQueryValue(ctx, "sort_by");
            if (sortBy.Length != 0)
            {
                var desc = FirstQueryValue(ctx, "sort_direction") == "desc";
                switch (sortBy)
                {
                    // String columns sort case-insensitively (func.lower + binary collation).
                    case "psk": channels = Order(channels, c => c.Psk.ToLowerInvariant(), desc, StringComparer.Ordinal); break;
                    case "name": channels = Order(channels, c => c.Name.ToLowerInvariant(), desc, StringComparer.Ordinal); break;
                    case "url": channels = Order(channels, c => c.Url.ToLowerInvariant(), desc, StringComparer.Ordinal); break;
                    case "id": channels = Order(channels, NumericId, desc); break;
                    case "uplink_enabled": channels = Order(channels, c => c.UplinkEnabled, desc); break;
                    case "downlink_enabled": channels = Order(channels, c => c.DownlinkEnabled, desc); break;
                    case "position_precision": channels = Order(channels, c => c.PositionPrecision, desc); break;
                    case "lora_region": channels = Order(channels, c => c.LoraRegion, desc); break;
                    case "lora_hop_limit": channels = Order(channels, c => c.LoraHopLimit, desc); break;
                    case "lora_tx_enabled": channels = Order(channels, c => c.LoraTxEnabled, desc); break;
                    case "lora_tx_power": channels = Order(channels, c => c.LoraTxPower, desc); break;
                    case "lora_sx126x_rx_boosted_gain": channels = Order(channels, c => c.LoraSx126xRxBoostedGain, desc); break;
                    case "modem_preset": channels = Order(channels, c => c.ModemPreset, desc); break;
                    default: return OtsJson.SuccessError(400, $"Invalid sort column: {sortBy}");
                }
            }

            return OtsJson.Paginate(ctx, channels.Select(OtsShapes.MeshtasticToJson).ToList());
        });

        api.MapPost("/channel", async (HttpContext ctx, IAdminStore<MeshtasticChannel> store, CancellationToken ct) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            // request.json is dereferenced outside any try block in OTS, so a
            // non-JSON content type is an uncaught 415 HTML page...
            if (!HasJsonContentType(ctx.Request.ContentType))
            {
                return FlaskHtml(415, UnsupportedMediaTypeBody);
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync(ct);
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                // ...unparseable JSON is Flask's generic 400 HTML page...
                return FlaskHtml(400, BadRequestBody);
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    // ...and a non-object body dies on .keys() → plain 500 HTML.
                    return FlaskHtml(500, InternalServerErrorBody);
                }

                MeshtasticChannelSet set;
                try
                {
                    set = root.TryGetProperty("url", out var urlElement) && IsTruthy(urlElement)
                        ? ParseFromUrl(urlElement)
                        : BuildFromFields(root);
                }
                catch (MeshtasticUrlException e)
                {
                    return OtsJson.SuccessError(400, e.Message);
                }

                return await SaveChannelsAsync(set, store, ct);
            }
        });

        api.MapDelete("/channel", async (HttpContext ctx, IAdminStore<MeshtasticChannel> store, CancellationToken ct) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            if (!ctx.Request.Query.ContainsKey("url"))
            {
                return OtsJson.SuccessError(400, "Please provide the URL of the channel to delete");
            }

            var url = MeshtasticUrl.HtmlEscape(FirstQueryValue(ctx, "url"));
            var channel = (await store.ListAsync(ct)).FirstOrDefault(c => c.Url == url);
            if (channel is null)
            {
                // OTS passes the None lookup result to db.session.delete; the
                // UnmappedInstanceError lands in the catch-all 400 body.
                return OtsJson.SuccessError(400, "Class 'builtins.NoneType' is not mapped");
            }

            try
            {
                await store.DeleteAsync(channel.Id, ct);
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(400, e.Message);
            }

            return OtsJson.SuccessTrue();
        });

        api.MapGet("/generate_psk", (HttpContext ctx) =>
            OtsAuth.Token(ctx) is null
                ? OtsJson.Unauthenticated()
                : Results.Json(new Dictionary<string, object?>
                {
                    ["success"] = true,
                    ["psk"] = MeshtasticUrl.EncodeUrlSafeBase64(RandomNumberGenerator.GetBytes(32)),
                }));
    }

    /// <summary>
    /// Mode A: fragment after the last '#', bleach-cleaned, '==' padding
    /// re-added, urlsafe-base64 decoded, parsed as a ChannelSet.
    /// </summary>
    private static MeshtasticChannelSet ParseFromUrl(JsonElement urlElement)
    {
        if (urlElement.ValueKind != JsonValueKind.String)
        {
            // Truthy non-string url: .split() blows up inside OTS's try block.
            throw new MeshtasticUrlException($"'{PythonTypeName(urlElement)}' object has no attribute 'split'");
        }

        var url = urlElement.GetString()!;
        var fragment = url[(url.LastIndexOf('#') + 1)..];
        var data = MeshtasticUrl.DecodePythonUrlSafeBase64(MeshtasticUrl.HtmlEscape(fragment) + "==");
        return MeshtasticUrl.ParseChannelSet(data);
    }

    /// <summary>
    /// Mode B: build a single-channel set from fields, replaying OTS's
    /// assignment order so the first failing field decides the 400 message.
    /// </summary>
    private static MeshtasticChannelSet BuildFromFields(JsonElement root)
    {
        var set = new MeshtasticChannelSet
        {
            ModemPreset = EnumFromLabel(TruthyOrNull(root, "modem_preset"), MeshtasticUrl.ModemPresetFromLabel),
            Region = EnumFromLabel(TruthyOrNull(root, "lora_region"), MeshtasticUrl.LoraRegionFromLabel),
            HopLimit = Uint32Field(TruthyOrNull(root, "lora_hop_limit")),
            TxEnabled = BoolField(Property(root, "lora_tx_enabled")),
            TxPower = Int32Field(TruthyOrNull(root, "lora_tx_power")),
            Sx126xRxBoostedGain = BoolField(Property(root, "lora_sx126x_rx_boosted_gain")),
        };

        var psk = Array.Empty<byte>();
        if (TruthyOrNull(root, "psk") is { } pskElement)
        {
            psk = MeshtasticUrl.DecodePythonUrlSafeBase64(BleachClean(pskElement));
        }

        var name = TruthyOrNull(root, "name") is { } nameElement
            ? BleachClean(nameElement)
            : throw new MeshtasticUrlException("bad argument type for built-in operation"); // name = None on a string field
        var uplinkEnabled = BoolField(Property(root, "uplink_enabled"));
        var downlinkEnabled = BoolField(Property(root, "downlink_enabled"));
        var positionPrecision = Uint32Field(TruthyOrNull(root, "position_precision"));

        set.Settings.Add(new MeshtasticChannelSettings
        {
            Raw = MeshtasticUrl.BuildChannelSettingsBytes(psk, name, uplinkEnabled, downlinkEnabled, positionPrecision),
            Psk = psk,
            Name = name,
            UplinkEnabled = uplinkEnabled,
            DownlinkEnabled = downlinkEnabled,
            PositionPrecision = positionPrecision,
        });
        set.LoraConfigRaw = MeshtasticUrl.BuildLoraConfigBytes(
            usePreset: true, set.ModemPreset, set.Region, set.HopLimit, set.TxEnabled, set.TxPower, set.Sx126xRxBoostedGain);
        return set;
    }

    /// <summary>OTS save_channel: one row per channel, each with its own canonical URL.</summary>
    private static async Task<IResult> SaveChannelsAsync(MeshtasticChannelSet set, IAdminStore<MeshtasticChannel> store, CancellationToken ct)
    {
        // A valid ChannelSet with zero channels never assigns `url` in OTS:
        // UnboundLocalError, uncaught → plain Flask 500.
        if (set.Settings.Count == 0)
        {
            return FlaskHtml(500, InternalServerErrorBody);
        }

        var existing = await store.ListAsync(ct);
        var urls = existing.Select(c => c.Url).ToHashSet(StringComparer.Ordinal);
        var nextId = OtsAuth.NextIntId(existing.Select(c => int.TryParse(c.Id, out var id) ? id : 0));

        var url = "";
        foreach (var channel in set.Settings)
        {
            url = MeshtasticUrl.BuildChannelUrl(channel.Raw, set.LoraConfigRaw);
            if (!urls.Add(url))
            {
                // Duplicate canonical URL (IntegrityError): silently skipped,
                // the request still ends in 200 success.
                continue;
            }

            try
            {
                await store.AddAsync(new MeshtasticChannel
                {
                    Id = (nextId++).ToString(),
                    Name = channel.Name,
                    Url = url,
                    Psk = MeshtasticUrl.EncodeUrlSafeBase64(channel.Psk),
                    UplinkEnabled = channel.UplinkEnabled,
                    DownlinkEnabled = channel.DownlinkEnabled,
                    PositionPrecision = channel.PositionPrecision,
                    LoraRegion = set.Region,
                    LoraHopLimit = set.HopLimit,
                    LoraTxEnabled = set.TxEnabled,
                    LoraTxPower = set.TxPower,
                    LoraSx126xRxBoostedGain = set.Sx126xRxBoostedGain,
                    ModemPreset = set.ModemPreset,
                }, ct);
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(400, e.Message);
            }
        }

        // "url" is only the LAST channel processed, inserted or skipped.
        return Results.Json(new Dictionary<string, object?> { ["success"] = true, ["url"] = url });
    }

    private static IResult FlaskHtml(int status, string body) =>
        Results.Content(body, "text/html; charset=utf-8", statusCode: status);

    // werkzeug Request.is_json: exact mimetype or application/*+json.
    private static bool HasJsonContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var mimetype = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return mimetype == "application/json"
            || (mimetype.StartsWith("application/", StringComparison.Ordinal) && mimetype.EndsWith("+json", StringComparison.Ordinal));
    }

    // Flask request.args.get: first occurrence of the query param, "" if absent.
    private static string FirstQueryValue(HttpContext ctx, string key) =>
        ctx.Request.Query.TryGetValue(key, out var values) && values.Count > 0 ? values[0] ?? "" : "";

    private static long NumericId(MeshtasticChannel channel) =>
        long.TryParse(channel.Id, out var id) ? id : long.MaxValue;

    private static IEnumerable<MeshtasticChannel> Order<TKey>(
        IEnumerable<MeshtasticChannel> rows, Func<MeshtasticChannel, TKey> key, bool desc, IComparer<TKey>? comparer = null) =>
        desc ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);

    private static JsonElement? Property(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) ? value : null;

    /// <summary>OTS's <c>x if request.json.get(k) else None</c> pattern.</summary>
    private static JsonElement? TruthyOrNull(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && IsTruthy(value) ? value : null;

    private static bool IsTruthy(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(),
        JsonValueKind.Array => element.GetArrayLength() != 0,
        JsonValueKind.String => element.GetString()!.Length != 0,
        JsonValueKind.Number => element.GetDouble() != 0,
        JsonValueKind.True => true,
        _ => false,
    };

    private static string PythonTypeName(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "dict",
        JsonValueKind.Array => "list",
        JsonValueKind.String => "str",
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.Number => element.TryGetInt64(out _) ? "int" : "float",
        _ => "NoneType",
    };

    // bleach.clean: HTML-escape strings, TypeError on anything else.
    private static string BleachClean(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? MeshtasticUrl.HtmlEscape(element.GetString()!)
            : throw new MeshtasticUrlException($"argument cannot be of '{PythonTypeName(element)}' type, must be of text type");

    // python-protobuf enum assignment: labels only; None/non-str/unknown raise.
    private static int EnumFromLabel(JsonElement? element, Func<string, int?> fromLabel)
    {
        if (element is null)
        {
            throw new MeshtasticUrlException("'NoneType' object cannot be interpreted as an integer");
        }

        var label = BleachClean(element.Value);
        return fromLabel(label)
            ?? throw new MeshtasticUrlException($"unknown enum label \"{label}\"");
    }

    // python-protobuf scalar assignment semantics (bool is an int; floats,
    // strings and None raise TypeError with upb's exact wording).
    private static long IntValueOf(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind == JsonValueKind.Null)
        {
            throw new MeshtasticUrlException("'NoneType' object cannot be interpreted as an integer");
        }

        var value = element.Value;
        return value.ValueKind switch
        {
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            _ => throw new MeshtasticUrlException($"'{PythonTypeName(value)}' object cannot be interpreted as an integer"),
        };
    }

    private static bool BoolField(JsonElement? element) => IntValueOf(element) != 0;

    private static int Uint32Field(JsonElement? element)
    {
        var value = IntValueOf(element);
        return value is >= 0 and <= uint.MaxValue
            ? unchecked((int)(uint)value)
            : throw new MeshtasticUrlException($"Value out of range: {value}");
    }

    private static int Int32Field(JsonElement? element)
    {
        var value = IntValueOf(element);
        return value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new MeshtasticUrlException($"Value out of range: {value}");
    }
}
