using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.Sdk;

/// <summary>
/// The FT-TAK plugin contract, implemented both by the built-in default plugins
/// (compiled into the server, removable from the admin console) and by uploaded
/// .zip plugins (a <c>plugin.json</c> manifest + assemblies, loaded into a
/// collectible <c>AssemblyLoadContext</c>). A plugin is a long-running service:
/// it is started when enabled, stopped when disabled or removed, and talks to
/// the server through <see cref="IPluginContext"/> (CoT ingest/broker, stores,
/// per-plugin settings).
/// </summary>
public interface IFtPlugin
{
    PluginManifest Manifest { get; }

    /// <summary>Begin the plugin's work. Must not block; spawn loops internally.</summary>
    Task StartAsync(IPluginContext context, CancellationToken ct);

    /// <summary>Stop all work started by <see cref="StartAsync"/>.</summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>Raised by the host after the plugin's settings were saved.</summary>
    Task OnSettingsChangedAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Live status object for the plugin's settings page (or null).</summary>
    object? GetStatus() => null;
}

/// <summary>A TAK device bound to a user: its uid and last-known callsign.</summary>
public readonly record struct OwnedEud(string Uid, string? Callsign);

/// <summary>Host services handed to a plugin at start.</summary>
public interface IPluginContext
{
    /// <summary>
    /// The host's service provider. Plugins resolve Application-layer ports from
    /// here (<c>ICotBroker</c>, <c>ICommandHandler&lt;IngestCotCommand,…&gt;</c>,
    /// <c>IAdminStore&lt;T&gt;</c>, <c>ISystemClock</c>, …).
    /// </summary>
    IServiceProvider Services { get; }

    ILogger Logger { get; }

    /// <summary>Per-plugin writable directory under the server's data dir.</summary>
    string DataDir { get; }

    /// <summary>
    /// The plugin's current settings, deserialized into <typeparamref name="T"/>.
    /// Values come from the admin settings page; missing keys keep the POCO's
    /// defaults. Re-read after <see cref="IFtPlugin.OnSettingsChangedAsync"/>.
    /// </summary>
    T GetSettings<T>() where T : class, new();

    /// <summary>
    /// Re-prime the server's channel-routing cache. Call after creating or
    /// changing channels so routing honours them without a restart.
    /// </summary>
    Task RefreshChannelRoutingAsync(CancellationToken ct);

    /// <summary>
    /// The username bound to a device uid (from &lt;auth&gt; or client-cert
    /// enrollment), or null when the device is unowned/unknown. Lets plugins
    /// attribute EUD traffic to an account (e.g. for role checks).
    /// </summary>
    Task<string?> ResolveEudOwnerAsync(string eudUid, CancellationToken ct);

    /// <summary>
    /// The TAK devices (uid + last-known callsign) bound to a username and seen
    /// recently — the reverse of <see cref="ResolveEudOwnerAsync"/>. Lets a
    /// plugin reach a user's phone from their account: e.g. mirror a DM a web
    /// session had with the assistant onto the same user's ATAK device.
    /// </summary>
    Task<IReadOnlyList<OwnedEud>> FindOwnedEudsAsync(string username, CancellationToken ct);

    /// <summary>
    /// Attach (<paramref name="add"/> = true) or detach a map object uid
    /// to/from a Data Sync mission — the full flow: content association,
    /// change-journal entry and the mission CoT broadcast to subscribers.
    /// Returns null on success, else a human-readable error.
    /// </summary>
    Task<string?> AssociateMissionItemAsync(string missionName, string uid, bool add, CancellationToken ct);

    /// <summary>
    /// Puts a plugin-provided job on the admin Schedules page. Call from
    /// <see cref="IFtPlugin.StartAsync"/>; the host runs <paramref name="runner"/>
    /// whenever the job is due (or Run now is pressed) and unregisters it when
    /// the plugin stops — the row stays, showing as not runnable.
    /// </summary>
    Task RegisterScheduledJobAsync(PluginJobSpec spec, IPluginJobRunner runner, CancellationToken ct);

    /// <summary>
    /// Installs a server-wide ingest filter (see <see cref="IPluginCotFilter"/>).
    /// Call from <see cref="IFtPlugin.StartAsync"/>; the host removes it when
    /// the plugin stops, so disabling the plugin lifts the filter.
    /// </summary>
    Task RegisterCotFilterAsync(IPluginCotFilter filter, CancellationToken ct);

    /// <summary>
    /// Register an HTTP endpoint served at
    /// <c>/api/plugins/{pluginId}/x/{route}</c>. The host's auth gate requires a
    /// valid token before dispatch (set <see cref="PluginEndpointSpec.RequireAdmin"/>
    /// to restrict to administrators). Call from <see cref="IFtPlugin.StartAsync"/>;
    /// handlers are unregistered when the plugin stops. Lets a plugin expose its
    /// own REST surface — webhooks, status, control actions — without touching the
    /// server's routing. The handler is host-neutral (<see cref="PluginHttpRequest"/>
    /// in, <see cref="PluginHttpResponse"/> out); do deeper work by resolving host
    /// services from <see cref="Services"/>.
    /// </summary>
    void MapEndpoint(PluginEndpointSpec spec, PluginEndpointHandler handler);
}
