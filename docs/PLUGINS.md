# FT-TAK Plugins

FT-TAK ships **built-in default plugins** (AIS Vessel Feed, Claude Assistant)
and loads **uploaded `.zip` plugin bundles**. Both implement the same contract:
`FrostTak.Plugins.Sdk.IFtPlugin`. Admin console → **Plugins** manages the
lifecycle: enable/disable starts and stops a plugin live, **Remove** uninstalls
it (a built-in can be re-added from the "Removed built-ins" list; an uploaded
bundle's files are deleted), and each plugin row links to its settings page —
rendered automatically from the plugin's declarative settings schema, so
uploaded plugins get a settings UI without shipping any frontend code.

> **Trust model:** an uploaded bundle is arbitrary code running with full server
> privileges. Upload and all other mutating routes require the `administrator`
> role; only install bundles you trust.

## The .zip bundle format

```
my-plugin.zip
├── plugin.json        ← manifest (required)
├── MyPlugin.dll       ← entry assembly (required)
└── <dependency>.dll   ← any third-party dependencies
```

`plugin.json`:

```json
{
  "id": "my-plugin",
  "name": "My Plugin",
  "version": "1.0.0",
  "author": "You",
  "kind": "backend",
  "description": "What it does",
  "entryAssembly": "MyPlugin.dll",
  "entryType": "MyNamespace.MyPlugin",
  "sha256": "<hex SHA-256 of MyPlugin.dll>",
  "settings": [
    { "key": "apiKey", "label": "API key", "type": "password" },
    { "key": "interval", "label": "Interval (s)", "type": "number", "default": "30" }
  ]
}
```

Rules:

- `sha256` is integrity-checked against `entryAssembly` on upload.
- **Do not bundle** `FrostTak.*`, `Microsoft.*` or `System.*` assemblies — they
  always resolve from the host so plugin and server agree on type identity
  (reference the server's `FrostTak.Plugins` project/assembly with
  `Private="false"`).
- Each bundle loads into its own collectible `AssemblyLoadContext`; removal
  unloads it. Settings field `type` is one of `text`, `password`, `number`,
  `boolean`, `textarea` — `password` values are write-only through the API.

## Writing a plugin

```csharp
using FrostTak.Plugins.Sdk;

public sealed class MyPlugin : IFtPlugin
{
    public PluginManifest Manifest { get; } = new()
    {
        Id = "my-plugin", Name = "My Plugin", Version = "1.0.0",
        Settings = [new PluginSettingField("interval", "Interval (s)", "number", Default: "30")],
    };

    public Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        var settings = context.GetSettings<MySettings>();   // POCO bound from the settings page
        // context.Services → host DI: ICotBroker, ICommandHandler<IngestCotCommand,…>,
        //                    IAdminStore<T>, ISystemClock, …
        // context.Logger, context.DataDir (per-plugin writable dir)
        // context.RefreshChannelRoutingAsync(ct) after creating/changing channels
        return Task.CompletedTask;                           // spawn loops; don't block
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    public Task OnSettingsChangedAsync(CancellationToken ct) => Task.CompletedTask; // re-read settings
    public object? GetStatus() => new { ok = true };         // shown on the settings page
}
```

Typical patterns (see the built-ins in `src/FrostTak.Plugins/BuiltIn/`):

- **Publish CoT**: build the XML, then
  `ingest.HandleAsync(new IngestCotCommand(xml, "plugin:my-plugin", outChannels))`
  — it is persisted, fanned out to TAK clients (channel-scoped when
  `outChannels` is set) and pushed to the web map like any device event.
- **Consume CoT**: `broker.Subscribe()` and read the envelope stream; skip your
  own `SourceId` to avoid answering yourself.
- **Appear as a contact**: publish a presence CoT (`a-f-G-U-C` with
  `<contact callsign="…" endpoint="*:-1:stcp"/>`) on a timer — see the Claude
  assistant.

## Built-in defaults

| Plugin | What it does | Key settings |
|---|---|---|
| **AIS Vessel Feed** (`ais`) | Creates the `AIS` channel and streams aisstream.io position reports into it as `a-n-S-X-M` vessel CoT (uid `AIS-{MMSI}`). Demo mode fabricates three moving vessels for testing without a key. | aisstream.io API key, bounding boxes, channel, CoT type, stale window, per-vessel throttle, demo mode |
| **Claude Assistant** (`claude-assistant`) | A messageable "Claude" EUD in the contacts roster. Answers GeoChat DMs and `@claude` mentions in All Chat Rooms through the Anthropic API; per-conversation history in memory. Offline until an API key is set. | Anthropic API key, model (default `claude-opus-4-8`), callsign, trigger word, system prompt, team, marker position, max tokens, history length |
