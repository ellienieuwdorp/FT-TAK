using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using FrostTak.Api.Security;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Plugins;
using FrostTak.Plugins.Sdk;

namespace FrostTak.Api.Plugins;

/// <summary>
/// Runtime home of the plugin system: holds the built-in default plugins and
/// any uploaded .zip plugins, reconciles them with the <see cref="PluginDescriptor"/>
/// registry (enabled/removed state survives restarts), starts/stops them on
/// toggle, and owns the .zip install/uninstall lifecycle. Uploaded plugins load
/// into a collectible <see cref="AssemblyLoadContext"/> so removal unloads them.
/// </summary>
public sealed class PluginHost(
    IServiceProvider services,
    IAdminStore<PluginDescriptor> store,
    FtTakOptions options,
    IChannelRouting channelRouting,
    ILoggerFactory loggerFactory)
{
    public const string ManifestFileName = "plugin.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ConcurrentDictionary so the unlocked read paths (list, status poll, settings
    // lookup) are safe against upload/remove mutations; _gate still serializes
    // every compound lifecycle operation (start/stop/toggle/remove/upload/save).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger _logger = loggerFactory.CreateLogger("Plugins");

    private sealed class Entry
    {
        public required IFtPlugin Plugin { get; init; }
        public required bool BuiltIn { get; init; }
        public string? InstallDir { get; init; }
        public PluginLoadContext? LoadContext { get; init; }
        public bool Running { get; set; }
        public string? LastError { get; set; }

        /// <summary>Scheduler kinds this plugin registered — unregistered on stop.</summary>
        public List<string> JobKinds { get; } = [];

        /// <summary>Ingest-filter keys this plugin registered — removed on stop.</summary>
        public List<string> FilterKeys { get; } = [];

        /// <summary>True once the plugin registered an HTTP endpoint — all pulled on stop.</summary>
        public bool HasEndpoints { get; set; }
    }

    private string PluginsRoot => Path.Combine(options.DataDir, "plugins");

    // ------------------------------------------------------------------ boot

    public async Task InitializeAsync(IEnumerable<IFtPlugin> builtIns, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var plugin in builtIns)
            {
                _plugins[plugin.Manifest.Id] = new Entry { Plugin = plugin, BuiltIn = true };
            }

            DiscoverUploaded();

            foreach (var (id, entry) in _plugins)
            {
                var row = await EnsureRowAsync(id, entry, ct);
                _settings[id] = row.SettingsJson;
                if (row.Enabled && !row.Removed)
                {
                    await StartEntryAsync(id, entry, ct);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DiscoverUploaded()
    {
        if (!Directory.Exists(PluginsRoot))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(PluginsRoot))
        {
            if (dir.EndsWith(".staging", StringComparison.OrdinalIgnoreCase))
            {
                // Leftover from an interrupted upload — never load unvalidated
                // bytes; clear it so it cannot linger.
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
                continue;
            }

            if (!File.Exists(Path.Combine(dir, ManifestFileName)))
            {
                continue; // a built-in plugin's data dir, not an install
            }

            try
            {
                var (plugin, context) = LoadFromDirectory(dir);
                if (_plugins.ContainsKey(plugin.Manifest.Id))
                {
                    _logger.LogWarning("Uploaded plugin {Id} clashes with a built-in; skipping {Dir}", plugin.Manifest.Id, dir);
                    context?.Unload();
                    continue;
                }

                _plugins[plugin.Manifest.Id] = new Entry
                {
                    Plugin = plugin,
                    BuiltIn = false,
                    InstallDir = dir,
                    LoadContext = context,
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load uploaded plugin from {Dir}", dir);
            }
        }
    }

    private async Task<PluginDescriptor> EnsureRowAsync(string id, Entry entry, CancellationToken ct)
    {
        var manifest = entry.Plugin.Manifest;
        var row = await store.GetAsync(id, ct);
        if (row is null)
        {
            row = new PluginDescriptor
            {
                Id = id,
                Name = manifest.Name,
                Version = manifest.Version,
                Kind = manifest.Kind,
                Author = manifest.Author,
                Description = manifest.Description,
                BuiltIn = entry.BuiltIn,
                Enabled = false, // plugins ship DISABLED — an admin enables what they want
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await store.AddAsync(row, ct);
            return row;
        }

        // Keep registry metadata in step with the loaded code.
        row.Name = manifest.Name;
        row.Version = manifest.Version;
        row.Kind = manifest.Kind;
        row.Author = manifest.Author;
        row.Description = manifest.Description;
        row.BuiltIn = entry.BuiltIn;
        await store.UpdateAsync(row, ct);
        return row;
    }

    // ------------------------------------------------------------- lifecycle

    private async Task StartEntryAsync(string id, Entry entry, CancellationToken ct)
    {
        if (entry.Running)
        {
            return;
        }

        try
        {
            var dataDir = Path.Combine(PluginsRoot, id);
            Directory.CreateDirectory(dataDir);
            var context = new PluginContext(
                services,
                loggerFactory.CreateLogger($"Plugins.{id}"),
                dataDir,
                () => { lock (_settings) { return _settings.TryGetValue(id, out var json) ? json : null; } },
                refreshCt => channelRouting.RefreshAsync(refreshCt),
                ResolveEudOwnerAsync,
                FindOwnedEudsAsync,
                AssociateMissionItemAsync,
                (spec, runner, jobCt) => RegisterPluginJobAsync(id, entry, spec, runner, jobCt),
                (filter, _) => { RegisterPluginFilter(id, entry, filter); return Task.CompletedTask; },
                (spec, handler) =>
                {
                    services.GetRequiredService<PluginEndpointRegistry>().Register(id, spec, handler);
                    entry.HasEndpoints = true;
                    _logger.LogInformation("Plugin {Id} registered endpoint {Method} /{Route}", id, spec.Method, spec.Route);
                });
            await entry.Plugin.StartAsync(context, ct);
            entry.Running = true;
            entry.LastError = null;
            _logger.LogInformation("Plugin {Id} started", id);
        }
        catch (Exception ex)
        {
            entry.LastError = ex.Message;
            _logger.LogError(ex, "Plugin {Id} failed to start", id);
        }
    }

    private async Task StopEntryAsync(string id, Entry entry, CancellationToken ct)
    {
        if (!entry.Running)
        {
            return;
        }

        try
        {
            await entry.Plugin.StopAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Plugin {Id} failed to stop cleanly", id);
        }

        entry.Running = false;

        // Pull the plugin's jobs out of the scheduler: the rows stay on the
        // Schedules page (showing not-runnable) and re-arm on next start.
        List<string> kinds;
        lock (entry.JobKinds)
        {
            kinds = [.. entry.JobKinds];
            entry.JobKinds.Clear();
        }

        if (kinds.Count > 0)
        {
            var registry = services.GetRequiredService<HostedServices.JobRegistry>();
            foreach (var kind in kinds)
            {
                registry.Unregister(kind);
            }
        }

        List<string> filterKeys;
        lock (entry.FilterKeys)
        {
            filterKeys = [.. entry.FilterKeys];
            entry.FilterKeys.Clear();
        }

        if (filterKeys.Count > 0)
        {
            var filters = services.GetRequiredService<FrostTak.Application.Cot.CotIngestFilters>();
            foreach (var key in filterKeys)
            {
                filters.Unregister(key);
            }
        }

        // Pull the plugin's HTTP endpoints out of the dispatch registry.
        if (entry.HasEndpoints)
        {
            services.GetRequiredService<PluginEndpointRegistry>().UnregisterPlugin(id);
            entry.HasEndpoints = false;
        }

        _logger.LogInformation("Plugin {Id} stopped", id);
    }

    private async Task RegisterPluginJobAsync(
        string pluginId, Entry entry, PluginJobSpec spec, IPluginJobRunner runner, CancellationToken ct)
    {
        var kind = $"plugin:{pluginId}:{spec.Id}";
        var registry = services.GetRequiredService<HostedServices.JobRegistry>();
        registry.Register(new HostedServices.PluginJobRunnerAdapter(kind, runner));
        lock (entry.JobKinds)
        {
            if (!entry.JobKinds.Contains(kind))
            {
                entry.JobKinds.Add(kind);
            }
        }

        // Seed the Schedules row on first registration; after that the admin's
        // schedule/enabled/param edits win — only identity fields resync.
        var jobs = services.GetRequiredService<IAdminStore<FrostTak.Domain.Jobs.ScheduledJob>>();
        var rowId = $"plugin-{pluginId}-{spec.Id}";
        var existing = await jobs.GetAsync(rowId, ct);
        if (existing is null)
        {
            await jobs.AddAsync(new FrostTak.Domain.Jobs.ScheduledJob
            {
                Id = rowId,
                Name = spec.Name,
                Kind = kind,
                Description = spec.Description,
                Enabled = spec.EnabledByDefault,
                IntervalMinutes = Math.Max(1, spec.IntervalMinutes),
                ParamDays = spec.ParamDays,
                CreatedAt = DateTimeOffset.UtcNow,
            }, ct);
        }
        else if (existing.Kind != kind || existing.Name != spec.Name || existing.Description != spec.Description)
        {
            existing.Kind = kind;
            existing.Name = spec.Name;
            existing.Description = spec.Description;
            await jobs.UpdateAsync(existing, ct);
        }

        _logger.LogInformation("Plugin {Id} registered scheduled job {Kind}", pluginId, kind);
    }

    private void RegisterPluginFilter(string pluginId, Entry entry, IPluginCotFilter filter)
    {
        var key = $"plugin:{pluginId}";
        var filters = services.GetRequiredService<FrostTak.Application.Cot.CotIngestFilters>();
        filters.Register(key, filter.ShouldIngest);
        lock (entry.FilterKeys)
        {
            if (!entry.FilterKeys.Contains(key))
            {
                entry.FilterKeys.Add(key);
            }
        }

        _logger.LogInformation("Plugin {Id} registered a CoT ingest filter", pluginId);
    }

    public async Task StopAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var (id, entry) in _plugins)
            {
                await StopEntryAsync(id, entry, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PluginDescriptor?> ToggleAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await store.GetAsync(id, ct) is not { } row || !_plugins.TryGetValue(id, out var entry))
            {
                return null;
            }

            // An enabled-but-failed plugin (Running=false with a LastError) is in
            // a retry state: toggling it tries to start it again rather than
            // flipping it off — otherwise the first click after a crash disables.
            if (row.Enabled && !row.Removed && !entry.Running && entry.LastError is not null)
            {
                await StartEntryAsync(id, entry, ct);
                return row;
            }

            row.Enabled = !row.Enabled;
            await store.UpdateAsync(row, ct);

            if (row.Enabled && !row.Removed)
            {
                await StartEntryAsync(id, entry, ct);
            }
            else
            {
                await StopEntryAsync(id, entry, ct);
            }

            return row;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stop and start an enabled plugin in place — the same sequence the
    /// toggle pair runs, so scheduled jobs, ingest filters and endpoints are
    /// unwound and re-registered against a fresh context. Null when unknown;
    /// a disabled/removed row is returned untouched (the endpoint rejects it
    /// rather than starting something the admin turned off).
    /// </summary>
    public async Task<(PluginDescriptor Row, bool Running, string? LastError)?> RestartAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await store.GetAsync(id, ct) is not { } row || !_plugins.TryGetValue(id, out var entry))
            {
                return null;
            }

            if (row.Enabled && !row.Removed)
            {
                await StopEntryAsync(id, entry, ct);
                await StartEntryAsync(id, entry, ct);
            }

            return (row, entry.Running, entry.LastError);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Remove a plugin. A built-in is stopped and marked removed (its code ships
    /// with the server, so it can be re-added later); an uploaded plugin is
    /// stopped, unloaded, and its files and registry row are deleted.
    /// </summary>
    public async Task<bool> RemoveAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_plugins.TryGetValue(id, out var entry))
            {
                return false;
            }

            await StopEntryAsync(id, entry, ct);

            if (entry.BuiltIn)
            {
                if (await store.GetAsync(id, ct) is { } row)
                {
                    row.Enabled = false;
                    row.Removed = true;
                    await store.UpdateAsync(row, ct);
                }

                return true;
            }

            _plugins.TryRemove(id, out _);
            entry.LoadContext?.Unload();
            await store.DeleteAsync(id, ct);
            if (entry.InstallDir is not null)
            {
                try { Directory.Delete(entry.InstallDir, recursive: true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not delete {Dir}", entry.InstallDir); }
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-add a previously removed built-in plugin.</summary>
    public async Task<bool> InstallBuiltInAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_plugins.TryGetValue(id, out var entry) || !entry.BuiltIn
                || await store.GetAsync(id, ct) is not { } row || !row.Removed)
            {
                return false;
            }

            row.Removed = false;
            row.Enabled = true;
            await store.UpdateAsync(row, ct);
            await StartEntryAsync(id, entry, ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- upload

    /// <summary>
    /// Install a plugin from an uploaded .zip bundle: <c>plugin.json</c> manifest
    /// (id/name/version/entryAssembly/entryType/sha256) + assemblies. Replaces an
    /// existing upload with the same id.
    /// </summary>
    public async Task<PluginManifest> UploadAsync(Stream zipStream, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            var manifestEntry = archive.GetEntry(ManifestFileName)
                ?? throw new InvalidDataException($"bundle has no {ManifestFileName}");

            PluginManifest manifest;
            await using (var manifestStream = manifestEntry.Open())
            {
                manifest = await JsonSerializer.DeserializeAsync<PluginManifest>(manifestStream, Json, ct)
                    ?? throw new InvalidDataException("empty manifest");
            }

            if (string.IsNullOrWhiteSpace(manifest.Id) || string.IsNullOrWhiteSpace(manifest.EntryAssembly)
                || string.IsNullOrWhiteSpace(manifest.EntryType) || string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                throw new InvalidDataException("manifest requires id, name, version, entryAssembly, entryType and sha256");
            }

            // The id becomes a directory name that is later deleted recursively on
            // remove — it must be a strict slug, never a path.
            if (!System.Text.RegularExpressions.Regex.IsMatch(manifest.Id, "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
                || manifest.Id is "." or "..")
            {
                throw new InvalidDataException("plugin id must be a slug: letters, digits, '.', '_', '-' (max 64 chars)");
            }

            if (archive.Entries.Count(e => string.Equals(e.FullName, ManifestFileName, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                throw new InvalidDataException("bundle contains more than one plugin.json");
            }

            if (_plugins.TryGetValue(manifest.Id, out var existing) && existing.BuiltIn)
            {
                throw new InvalidDataException($"'{manifest.Id}' is a built-in plugin id");
            }

            // Extract to a staging dir first; guard against zip-slip. Defence in
            // depth: the install dir itself must resolve under the plugins root.
            var pluginsRoot = Path.GetFullPath(PluginsRoot);
            var finalDir = Path.GetFullPath(Path.Combine(pluginsRoot, manifest.Id));
            if (!finalDir.StartsWith(pluginsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException("plugin id escapes the plugins directory");
            }

            var stagingDir = finalDir + ".staging";
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }

                Directory.CreateDirectory(stagingDir);
                var stagingRoot = Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar;
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue; // directory entry
                    }

                    var destination = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                    if (!destination.StartsWith(stagingRoot, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"bundle entry escapes the install dir: {entry.FullName}");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }

                // Re-read the manifest from the extracted files so the bytes we
                // validated are exactly the bytes LoadFromDirectory will load.
                manifest = JsonSerializer.Deserialize<PluginManifest>(
                    await File.ReadAllTextAsync(Path.Combine(stagingDir, ManifestFileName), ct), Json)
                    ?? throw new InvalidDataException("unreadable manifest");

                // Integrity: the entry assembly must hash to the manifest's sha256.
                var entryPath = Path.GetFullPath(Path.Combine(stagingDir, manifest.EntryAssembly!));
                if (!entryPath.StartsWith(stagingRoot, StringComparison.Ordinal) || !File.Exists(entryPath))
                {
                    throw new InvalidDataException($"entry assembly {manifest.EntryAssembly} missing from bundle");
                }

                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(entryPath, ct)));
                if (!hash.Equals(manifest.Sha256!.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("entry assembly sha256 does not match the manifest");
                }

                // Replace an existing upload with the same id.
                if (existing is not null)
                {
                    await StopEntryAsync(manifest.Id, existing, ct);
                    _plugins.TryRemove(manifest.Id, out _);
                    existing.LoadContext?.Unload();
                }

                if (Directory.Exists(finalDir))
                {
                    Directory.Delete(finalDir, recursive: true);
                }

                Directory.Move(stagingDir, finalDir);
            }
            finally
            {
                // A failed/rejected upload must never leave a staging dir behind —
                // DiscoverUploaded would load (and execute) it on the next boot.
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Could not delete staging dir {Dir}", stagingDir); }
                }
            }

            var (plugin, loadContext) = LoadFromDirectory(finalDir);
            var loaded = new Entry
            {
                Plugin = plugin,
                BuiltIn = false,
                InstallDir = finalDir,
                LoadContext = loadContext,
            };
            _plugins[plugin.Manifest.Id] = loaded;

            var row = await EnsureRowAsync(plugin.Manifest.Id, loaded, ct);
            if (!row.Enabled || row.Removed)
            {
                row.Enabled = true;
                row.Removed = false;
                await store.UpdateAsync(row, ct);
            }

            lock (_settings) { _settings[plugin.Manifest.Id] = row.SettingsJson; }
            await StartEntryAsync(plugin.Manifest.Id, loaded, ct);
            _logger.LogInformation("Installed uploaded plugin {Id} v{Version}", plugin.Manifest.Id, plugin.Manifest.Version);
            return plugin.Manifest;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> ResolveEudOwnerAsync(string eudUid, CancellationToken ct)
    {
        var factory = services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Infrastructure.Persistence.TakDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.Euds.Where(e => e.Uid == eudUid).Select(e => e.Username), ct);
    }

    // Reverse of ResolveEudOwnerAsync: a username's devices seen in the last
    // 24h (older ones are almost certainly offline, and addressing a dead uid
    // just sends a DM nowhere). Case-insensitive on the username so a web
    // login and a cert CN that differ only in case still match.
    private async Task<IReadOnlyList<FrostTak.Plugins.Sdk.OwnedEud>> FindOwnedEudsAsync(string username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return [];
        }

        var factory = services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Infrastructure.Persistence.TakDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var cutoff = services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>().UtcNow.AddHours(-24);
        var rows = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.Euds.Where(e => e.Username != null
                    && e.Username.ToLower() == username.ToLower()
                    && e.LastSeen >= cutoff)
                .Select(e => new { e.Uid, e.Callsign }), ct);
        return rows.Select(r => new FrostTak.Plugins.Sdk.OwnedEud(r.Uid, r.Callsign)).ToList();
    }

    // Mirrors MissionWebEndpoints' item association: content link + change
    // journal + mission CoT push, so plugin-attached items behave exactly like
    // web-attached ones for subscribed ATAK clients.
    private async Task<string?> AssociateMissionItemAsync(string missionName, string uid, bool add, CancellationToken ct)
    {
        var missions = services.GetRequiredService<FrostTak.Application.Admin.IAdminStore<Domain.Missions.Mission>>();
        var mission = (await missions.ListAsync(ct))
            .FirstOrDefault(m => string.Equals(m.Name, missionName, StringComparison.OrdinalIgnoreCase));
        if (mission is null)
        {
            return $"mission '{missionName}' not found";
        }

        var missionData = services.GetRequiredService<MissionDataService>();
        var clock = services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
        var broker = services.GetRequiredService<FrostTak.Application.Messaging.ICotBroker>();
        var cotStore = services.GetRequiredService<FrostTak.Application.Ports.ICotStore>();

        if (add)
        {
            if (!missionData.AddUid(mission.Name, uid, clock.UtcNow, "plugin"))
            {
                return $"'{uid}' is already in mission '{mission.Name}'";
            }

            missionData.RecordChange(new MissionChangeEntry(
                "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, "plugin", uid, null));
            await MissionChangeBroadcaster.PushAsync(
                broker, cotStore, clock, mission, "ADD_CONTENT", uid, "plugin", ct);
        }
        else
        {
            if (!missionData.RemoveUid(mission.Name, uid))
            {
                return $"'{uid}' is not in mission '{mission.Name}'";
            }

            missionData.RecordChange(new MissionChangeEntry(
                "REMOVE_CONTENT", mission.Name, mission.Id, clock.UtcNow, "plugin", uid, null));
            await MissionChangeBroadcaster.PushAsync(
                broker, cotStore, clock, mission, "REMOVE_CONTENT", uid, "plugin", ct);
        }

        return null;
    }

    private static (IFtPlugin Plugin, PluginLoadContext Context) LoadFromDirectory(string dir)
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            File.ReadAllText(Path.Combine(dir, ManifestFileName)), Json)
            ?? throw new InvalidDataException("unreadable manifest");
        var entryPath = Path.GetFullPath(Path.Combine(dir, manifest.EntryAssembly
            ?? throw new InvalidDataException("manifest has no entryAssembly")));
        if (!entryPath.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("entryAssembly escapes the install dir");
        }

        var context = new PluginLoadContext(entryPath);
        var assembly = context.LoadFromAssemblyPath(entryPath);
        var type = assembly.GetType(manifest.EntryType
            ?? throw new InvalidDataException("manifest has no entryType"))
            ?? throw new InvalidDataException($"type {manifest.EntryType} not found in {manifest.EntryAssembly}");

        if (!typeof(IFtPlugin).IsAssignableFrom(type))
        {
            throw new InvalidDataException($"{manifest.EntryType} does not implement IFtPlugin");
        }

        var plugin = (IFtPlugin)(Activator.CreateInstance(type)
            ?? throw new InvalidDataException($"could not construct {manifest.EntryType}"));
        return (plugin, context);
    }

    // -------------------------------------------------------------- settings

    public string? GetSettingsJson(string id)
    {
        lock (_settings) { return _settings.TryGetValue(id, out var json) ? json : null; }
    }

    /// <summary>
    /// Read-modify-write the plugin's settings under the host gate, so saves are
    /// serialized against each other and against every lifecycle transition
    /// (plugins restart themselves from the settings-changed hook).
    /// </summary>
    public async Task<bool> UpdateSettingsAsync(string id, Action<System.Text.Json.Nodes.JsonObject> mutate, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_plugins.TryGetValue(id, out var entry) || await store.GetAsync(id, ct) is not { } row)
            {
                return false;
            }

            var stored = string.IsNullOrWhiteSpace(row.SettingsJson)
                ? []
                : System.Text.Json.Nodes.JsonNode.Parse(row.SettingsJson) as System.Text.Json.Nodes.JsonObject ?? [];
            mutate(stored);
            var json = stored.ToJsonString();

            row.SettingsJson = json;
            await store.UpdateAsync(row, ct);
            lock (_settings) { _settings[id] = json; }

            try
            {
                await entry.Plugin.OnSettingsChangedAsync(ct);
            }
            catch (Exception ex)
            {
                entry.LastError = ex.Message;
                _logger.LogWarning(ex, "Plugin {Id} settings-change hook failed", id);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ read

    /// <summary>
    /// Re-zip an uploaded plugin's install directory into a downloadable bundle
    /// (the original .zip is not kept after extraction). Built-ins ship inside
    /// the server assembly and have no bundle — returns null for them, as for
    /// unknown ids. The install dir doubles as the plugin's data dir, so any
    /// runtime files it wrote ride along; the route is admin-only.
    /// </summary>
    public async Task<(byte[] Bytes, string FileName)?> GetBundleAsync(string id, CancellationToken ct)
    {
        // Under the gate so a concurrent remove/re-upload can't delete or swap
        // the directory mid-zip.
        await _gate.WaitAsync(ct);
        try
        {
            if (!_plugins.TryGetValue(id, out var entry) || entry.BuiltIn
                || entry.InstallDir is null || !Directory.Exists(entry.InstallDir))
            {
                return null;
            }

            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                var root = Path.GetFullPath(entry.InstallDir) + Path.DirectorySeparatorChar;
                foreach (var file in Directory.EnumerateFiles(entry.InstallDir, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetFullPath(file)[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
                    archive.CreateEntryFromFile(file, relative);
                }
            }

            var manifest = entry.Plugin.Manifest;
            return (buffer.ToArray(), $"{manifest.Id}-{manifest.Version}.zip");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<object>> ListAsync(CancellationToken ct)
    {
        var rows = (await store.ListAsync(ct)).ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<object>();
        foreach (var (id, entry) in _plugins.OrderBy(p => p.Value.Plugin.Manifest.Name, StringComparer.OrdinalIgnoreCase))
        {
            rows.TryGetValue(id, out var row);
            var manifest = entry.Plugin.Manifest;
            result.Add(new
            {
                id,
                name = manifest.Name,
                version = manifest.Version,
                author = manifest.Author,
                description = manifest.Description,
                kind = manifest.Kind,
                builtIn = entry.BuiltIn,
                enabled = row?.Enabled ?? false,
                removed = row?.Removed ?? false,
                running = entry.Running,
                lastError = entry.LastError,
                hasSettings = manifest.Settings.Count > 0,
            });
        }

        return result;
    }

    public bool TryGet(string id, out IFtPlugin plugin, out bool running, out string? lastError)
    {
        if (_plugins.TryGetValue(id, out var entry))
        {
            plugin = entry.Plugin;
            running = entry.Running;
            lastError = entry.LastError;
            return true;
        }

        plugin = null!;
        running = false;
        lastError = null;
        return false;
    }
}

/// <summary>
/// Collectible load context for one uploaded plugin. Host-shared assemblies
/// (FrostTak.*, Microsoft.*, System.*) always resolve from the default context
/// so plugin and host agree on type identity; everything else resolves from the
/// bundle via <see cref="AssemblyDependencyResolver"/>.
/// </summary>
internal sealed class PluginLoadContext(string entryAssemblyPath)
    : AssemblyLoadContext(name: Path.GetFileNameWithoutExtension(entryAssemblyPath), isCollectible: true)
{
    private readonly AssemblyDependencyResolver _resolver = new(entryAssemblyPath);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (name is not null &&
            (name.StartsWith("FrostTak.", StringComparison.Ordinal)
             || name.StartsWith("Microsoft.", StringComparison.Ordinal)
             || name.StartsWith("System.", StringComparison.Ordinal)))
        {
            return null; // defer to the default (host) context
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }
}

/// <summary>Per-plugin view of the host handed to <see cref="IFtPlugin.StartAsync"/>.</summary>
internal sealed class PluginContext(
    IServiceProvider services,
    ILogger logger,
    string dataDir,
    Func<string?> settingsJson,
    Func<CancellationToken, Task> refreshChannelRouting,
    Func<string, CancellationToken, Task<string?>> resolveEudOwner,
    Func<string, CancellationToken, Task<IReadOnlyList<FrostTak.Plugins.Sdk.OwnedEud>>> findOwnedEuds,
    Func<string, string, bool, CancellationToken, Task<string?>> associateMissionItem,
    Func<PluginJobSpec, IPluginJobRunner, CancellationToken, Task> registerScheduledJob,
    Func<IPluginCotFilter, CancellationToken, Task> registerCotFilter,
    Action<PluginEndpointSpec, PluginEndpointHandler> mapEndpoint) : IPluginContext
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IServiceProvider Services => services;

    public ILogger Logger => logger;

    public string DataDir => dataDir;

    public T GetSettings<T>() where T : class, new()
    {
        var json = settingsJson();
        if (string.IsNullOrWhiteSpace(json))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Json) ?? new T();
        }
        catch (JsonException)
        {
            return new T();
        }
    }

    public Task RefreshChannelRoutingAsync(CancellationToken ct) => refreshChannelRouting(ct);

    public Task<string?> ResolveEudOwnerAsync(string eudUid, CancellationToken ct) =>
        resolveEudOwner(eudUid, ct);

    public Task<IReadOnlyList<FrostTak.Plugins.Sdk.OwnedEud>> FindOwnedEudsAsync(string username, CancellationToken ct) =>
        findOwnedEuds(username, ct);

    public Task<string?> AssociateMissionItemAsync(string missionName, string uid, bool add, CancellationToken ct) =>
        associateMissionItem(missionName, uid, add, ct);

    public Task RegisterScheduledJobAsync(PluginJobSpec spec, IPluginJobRunner runner, CancellationToken ct) =>
        registerScheduledJob(spec, runner, ct);

    public Task RegisterCotFilterAsync(IPluginCotFilter filter, CancellationToken ct) =>
        registerCotFilter(filter, ct);

    public void MapEndpoint(PluginEndpointSpec spec, PluginEndpointHandler handler) =>
        mapEndpoint(spec, handler);
}

/// <summary>Starts the plugin system once the host is up; stops it on shutdown.</summary>
public sealed class PluginHostService(PluginHost host, IEnumerable<FrostTak.Plugins.Sdk.IFtPlugin> builtIns)
    : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        host.InitializeAsync(builtIns, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        host.StopAllAsync(cancellationToken);
}
