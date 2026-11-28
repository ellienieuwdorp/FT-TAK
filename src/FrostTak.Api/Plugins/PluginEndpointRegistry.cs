using System.Collections.Concurrent;
using FrostTak.Plugins.Sdk;

namespace FrostTak.Api.Plugins;

/// <summary>
/// Runtime registry of plugin-provided HTTP endpoints, mirroring the job-registry
/// pattern: a plugin registers handlers in <c>StartAsync</c> and they are pulled
/// when it stops. A single static catch-all route
/// (<c>/api/plugins/{pluginId}/x/{**route}</c>, see <see cref="PluginDispatchEndpoints"/>)
/// dispatches into this registry, so handlers added after the ASP.NET pipeline is
/// built still serve traffic. Singleton.
/// </summary>
public sealed class PluginEndpointRegistry
{
    public sealed record Registration(string PluginId, PluginEndpointSpec Spec, PluginEndpointHandler Handler);

    // Key: "{pluginId}\n{METHOD}\n{route}" — exact match, case-normalised.
    private readonly ConcurrentDictionary<string, Registration> _map = new();

    private static string Key(string pluginId, string method, string route) =>
        $"{pluginId}\n{method.ToUpperInvariant()}\n{route.Trim('/')}";

    public void Register(string pluginId, PluginEndpointSpec spec, PluginEndpointHandler handler) =>
        _map[Key(pluginId, spec.Method, spec.Route)] = new Registration(pluginId, spec, handler);

    /// <summary>Remove every endpoint a plugin registered (called when it stops).</summary>
    public void UnregisterPlugin(string pluginId)
    {
        foreach (var key in _map.Keys)
        {
            if (_map.TryGetValue(key, out var reg) && reg.PluginId == pluginId)
            {
                _map.TryRemove(key, out _);
            }
        }
    }

    public bool TryResolve(string pluginId, string method, string route, out Registration registration) =>
        _map.TryGetValue(Key(pluginId, method, route), out registration!);

    /// <summary>All registered endpoints — surfaced on the admin Development page.</summary>
    public IReadOnlyList<Registration> List() => _map.Values.ToList();
}
