# FT-TAK Plugin Development

Plugins are first-class extensions of the server. A plugin can expose REST
endpoints, run scheduled jobs, draw on the live map, send and receive chat,
manage users/groups/roles, drive missions, and persist its own state — most of
it by resolving the server's own services. This is the complete reference.

- **Worked example:** `src/FrostTak.Plugins/BuiltIn/ExamplePlugin.cs` exercises
  every capability below and ships disabled — enable it from **Admin → Plugins**.
- **In-app reference:** **Admin → Development** renders this catalogue and lists
  what plugins have registered live.

---

## 1. What a plugin is

A plugin implements `IFtPlugin` (`FrostTak.Plugins.Sdk`). It is a long-running
service: the host calls `StartAsync` when it's enabled and `StopAsync` when it's
disabled or removed. Two kinds exist, same contract:

- **Built-in** — compiled into the server, DI-registered in `Program.cs`. Shows
  in the Plugins list and is *removable* (marked removed, re-addable).
- **Uploaded `.zip`** — a `plugin.json` manifest + assemblies, uploaded in the
  admin console, loaded into a **collectible** `AssemblyLoadContext` so removal
  truly unloads it.

**All plugins ship DISABLED.** An admin enables each one — an uploaded bundle is
arbitrary server-side code, so this is deliberate.

```csharp
public interface IFtPlugin
{
    PluginManifest Manifest { get; }
    Task StartAsync(IPluginContext context, CancellationToken ct); // must not block — spawn loops
    Task StopAsync(CancellationToken ct);                          // tear down what StartAsync started
    Task OnSettingsChangedAsync(CancellationToken ct) => Task.CompletedTask;
    object? GetStatus() => null;                                   // live status for the settings page
}
```

> **Rule:** `StartAsync` must return promptly. Do ongoing work on a background
> `Task` bound to a `CancellationTokenSource` you cancel in `StopAsync`.

---

## 2. The context — `IPluginContext`

Handed to `StartAsync`. Four first-class helpers, plus `Services` — the host's DI
container, which is where most capability comes from.

```csharp
public interface IPluginContext
{
    IServiceProvider Services { get; }   // resolve ANY host service (the real power)
    ILogger Logger { get; }
    string DataDir { get; }              // per-plugin writable dir: {server data}/plugins/{id}

    T GetSettings<T>() where T : class, new();

    Task RefreshChannelRoutingAsync(CancellationToken ct);
    Task<string?> ResolveEudOwnerAsync(string eudUid, CancellationToken ct);
    Task<string?> AssociateMissionItemAsync(string missionName, string uid, bool add, CancellationToken ct);
    Task RegisterScheduledJobAsync(PluginJobSpec spec, IPluginJobRunner runner, CancellationToken ct);
    void MapEndpoint(PluginEndpointSpec spec, PluginEndpointHandler handler);
}
```

Resolve a host service with:

```csharp
var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
```

---

## 3. The manifest

```csharp
public PluginManifest Manifest { get; } = new()
{
    Id = "example",            // stable slug, registry key: ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$
    Name = "Example Plugin",
    Version = "1.0.0",
    Author = "FT-TAK",
    Description = "…",
    Settings = [ /* PluginSettingField… */ ],
};
```

For an uploaded `.zip`, the manifest is a `plugin.json` file carrying the same
fields plus loader info — see §12.

---

## 4. Settings (schema-driven page, no frontend)

List `PluginSettingField`s in the manifest and the admin gets a settings form for
free. Read the values into a POCO with `GetSettings<T>()`.

```csharp
Settings =
[
    new PluginSettingField("apiKey", "API key", Type: "password", Help: "Stored write-only."),
    new PluginSettingField("intervalMinutes", "Poll interval", Type: "number", Default: "15"),
    new PluginSettingField("enabled", "Enable feed", Type: "boolean", Default: "true"),
];

// field Type ∈ text | password | number | boolean | textarea
sealed class MySettings { public string ApiKey { get; set; } = ""; public int IntervalMinutes { get; set; } = 15; }

var s = context.GetSettings<MySettings>();     // re-read after OnSettingsChangedAsync
```

`password` fields are **write-only** through the API (reads return a mask).

---

## 5. HTTP endpoints — `MapEndpoint`

Register REST handlers served at **`/api/plugins/{pluginId}/x/{route}`**. The
`/api/` prefix means a valid auth token is already required; set
`RequireAdmin: true` to restrict to administrators. Handlers are unregistered
automatically when the plugin stops.

```csharp
context.MapEndpoint(
    new PluginEndpointSpec("GET", "status", RequireAdmin: false, Description: "Live status."),
    async (req, ct) => PluginHttpResponse.Json(new { ok = true, caller = req.CallerUsername }));

context.MapEndpoint(
    new PluginEndpointSpec("POST", "marker", RequireAdmin: true),
    async (req, ct) =>
    {
        var body = req.Json<MarkerBody>();            // deserialize JSON body
        if (body is null) return PluginHttpResponse.Error("bad body");
        // … do work via context.Services …
        return PluginHttpResponse.Json(new { ok = true });
    });
```

The handler is **host-neutral**: `PluginHttpRequest` in (method, subpath, query,
headers, body, `CallerUsername`, `CallerRole`, `IsAdmin`, `Json<T>()`),
`PluginHttpResponse` out (`Json` / `Text` / `NoContent` / `Error` / `NotFound`).
Routes match exactly; to take a variable tail, register a prefix and read
`request.Subpath`. Call it:

```sh
curl -H "Authentication-Token: $TOKEN" https://host/api/plugins/example/x/status
```

---

## 6. Scheduled jobs

Register a job in `StartAsync`; it appears on **Admin → Schedules**. Implement
`IPluginJobRunner` (often on the plugin class itself) — the host runs it on
interval or when an admin clicks **Run now**, and unregisters it on stop (the row
stays, showing as not runnable, and re-arms next start).

```csharp
public sealed class MyPlugin : IFtPlugin, IPluginJobRunner
{
    public async Task StartAsync(IPluginContext ctx, CancellationToken ct) =>
        await ctx.RegisterScheduledJobAsync(
            new PluginJobSpec("digest", "Hourly digest", "…", EnabledByDefault: false, IntervalMinutes: 60),
            this, ct);

    public async Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
        => "ran ok";    // returned string becomes the job's last result
}
```

---

## 7. Update the map (CoT)

Build CoT with the static `CotFactory`, then hand it to the ingest command
handler. It is persisted and fanned out to TAK clients + the web map exactly like
device traffic. Pass out-channels to scope delivery (omit = `__ANON__` broadcast).

```csharp
var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
var xml = CotFactory.BuildMarker("my-uid", "a-f-G", "Callsign", lat, lon, now);
await ingest.HandleAsync(new IngestCotCommand(xml, "plugin:my", outChannels: null), ct);
```

`CotFactory` builders: `BuildMarker`, `BuildShape` (polygon/polyline `u-d-f`),
`BuildCircle` (`u-d-c-c`), `BuildGeoChat` (`b-t-f`), `BuildDelete` (`t-x-d-d`),
`BuildCasEvac`. Remove a marker with `BuildDelete(uid, now)`.

---

## 8. Comms — send & receive chat

Receive by subscribing to the broker; send by ingesting a GeoChat.

```csharp
var broker = context.Services.GetRequiredService<ICotBroker>();
await using var sub = broker.Subscribe();
await foreach (var env in sub.ReadAllAsync(ct))
{
    if (env.SourceId == "plugin:my" || env.Event.Type != "b-t-f") continue;   // skip echoes / non-chat
    // parse env.Event.RawXml for <remarks> text, senderCallsign, uid0 …
}

// Broadcast, or DM by passing destCallsign + destUid:
var reply = CotFactory.BuildGeoChat("plugin:my", "MyBot", "hello", now, destCallsign: cs, destUid: uid);
await ingest.HandleAsync(new IngestCotCommand(reply, "plugin:my"), ct);
```

To make the plugin appear as a messageable **contact**, periodically ingest a
presence CoT (`a-f-G-U-C`) — see `ClaudeAssistantPlugin.PresenceLoopAsync`.

---

## 9. Users, groups, roles, channels

Everything is an `IAdminStore<T>` with `GetAsync / AddAsync / UpdateAsync /
DeleteAsync / ListAsync`. After changing memberships/subscriptions, call
`context.RefreshChannelRoutingAsync(ct)` so routing picks them up.

```csharp
var users    = context.Services.GetRequiredService<IAdminStore<User>>();
var groups   = context.Services.GetRequiredService<IAdminStore<Group>>();         // teams + channels
var members  = context.Services.GetRequiredService<IAdminStore<GroupMember>>();   // user↔group
var channels = context.Services.GetRequiredService<IAdminStore<UserChannel>>();   // routing subscriptions

await groups.AddAsync(new Group { Id = "Ops", Name = "Ops", Type = "channel" }, ct);
await context.RefreshChannelRoutingAsync(ct);
```

Attribute device traffic to an account with
`await context.ResolveEudOwnerAsync(eudUid, ct)` (→ username or null).

---

## 10. Missions, roster, settings, server config

```csharp
// Missions + data sync (full journal + subscriber broadcast):
var missions = context.Services.GetRequiredService<IAdminStore<Mission>>();
await context.AssociateMissionItemAsync("Recon", markerUid, add: true, ct);

// Online EUD roster:
var q = context.Services.GetRequiredService<IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Eud>>>();
var online = await q.HandleAsync(new GetOnlineEudsQuery(), ct);

// Server config (read):
var opts = context.Services.GetRequiredService<FtTakOptions>();
```

---

## 11. Persisting state

1. **Files** — `context.DataDir` is a per-plugin writable directory that survives
   restarts (databases, caches, downloads).
2. **Settings** — `GetSettings<T>()` for config-style values.
3. **Shared DB** — resolve `IDbContextFactory<TakDbContext>` for structured state
   in the server's database.

```csharp
await File.AppendAllTextAsync(Path.Combine(context.DataDir, "log.txt"), line, ct);
```

---

## 12. Packaging an uploaded `.zip`

Build a class library that references `FrostTak.Plugins` (and transitively
`FrostTak.Application`), then zip the compiled assembly with a `plugin.json`:

```json
{
  "id": "weather",
  "name": "Weather Overlay",
  "version": "1.0.0",
  "author": "you",
  "description": "…",
  "entryAssembly": "Weather.dll",
  "entryType": "Weather.WeatherPlugin",
  "sha256": "<hex SHA-256 of Weather.dll>",
  "settings": [ { "key": "apiKey", "label": "API key", "type": "password" } ]
}
```

Rules the loader enforces: `id` must match the slug regex and not clash with a
built-in; `entryAssembly` must stay inside the bundle; its **SHA-256 must match**
`sha256`; the entry type must implement `IFtPlugin` with a **parameterless
constructor** (no constructor injection — you get `IPluginContext` at
`StartAsync`). Upload cap is 64 MB. Assemblies named `FrostTak.*`,
`Microsoft.*`, `System.*` resolve from the host so SDK/framework types keep
identity across the load-context boundary — **don't ship them in your zip.**

---

## 13. Security model

- Plugins run **in-process** with the server's full privileges. Built-ins are
  reviewed code; uploaded bundles are arbitrary code — hence disabled-by-default
  and admin-only enable/upload.
- Plugin HTTP endpoints inherit the `/api/` auth gate (valid token required);
  `RequireAdmin` adds a role check. There is no anonymous plugin endpoint.
- `password` settings are write-only via the API.
- Secrets belong in settings (`password` type) or `DataDir`, never in source.

---

## 14. Lifecycle summary

| Event | Host does | Your plugin |
|-------|-----------|-------------|
| Enable | constructs `IPluginContext`, calls `StartAsync` | register endpoints/jobs, spawn loops |
| Settings saved | persists, calls `OnSettingsChangedAsync` | re-read `GetSettings<T>()` |
| Disable / Remove | calls `StopAsync`, unregisters endpoints + jobs | cancel loops, flush state |
| Status poll | calls `GetStatus()` | return a small object |

Read `ExamplePlugin.cs` next — it's this whole document in runnable form.
