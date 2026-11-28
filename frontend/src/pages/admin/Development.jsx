import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { getDevInfo } from '../../api.js';

// Code-block helper — matches the app's only <pre> style (PluginDetail.jsx).
function Code({ children }) {
  return (
    <pre className="data-table__mono" style={{ margin: 0, whiteSpace: 'pre-wrap', lineHeight: 1.5 }}>
      {children}
    </pre>
  );
}

const SNIPPETS = {
  skeleton: `public sealed class MyPlugin : IFtPlugin
{
    public PluginManifest Manifest { get; } = new()
    {
        Id = "myplugin", Name = "My Plugin", Version = "1.0.0",
        Settings = [ new PluginSettingField("apiKey", "API key", Type: "password") ],
    };

    public async Task StartAsync(IPluginContext ctx, CancellationToken ct)
    {
        // register endpoints / jobs, spawn background loops — must NOT block
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}`,
  endpoint: `// Serves at /api/plugins/myplugin/x/status  (auth-gated; RequireAdmin tightens it)
ctx.MapEndpoint(
    new PluginEndpointSpec("GET", "status", RequireAdmin: false),
    async (req, ct) => PluginHttpResponse.Json(new { ok = true, caller = req.CallerUsername }));`,
  job: `// Shows on Admin → Schedules; the class implements IPluginJobRunner.
await ctx.RegisterScheduledJobAsync(
    new PluginJobSpec("digest", "Hourly digest", IntervalMinutes: 60), this, ct);

public async Task<string> RunAsync(ScheduledJob job, CancellationToken ct) => "ran ok";`,
  map: `var ingest = ctx.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
var xml = CotFactory.BuildMarker("my-uid", "a-f-G", "Callsign", lat, lon, now);
await ingest.HandleAsync(new IngestCotCommand(xml, "plugin:my"), ct);`,
  comms: `var broker = ctx.Services.GetRequiredService<ICotBroker>();
await using var sub = broker.Subscribe();
await foreach (var env in sub.ReadAllAsync(ct)) {
    if (env.SourceId == "plugin:my" || env.Event.Type != "b-t-f") continue; // skip echoes/non-chat
    // reply with a DM:
    var reply = CotFactory.BuildGeoChat("plugin:my", "MyBot", "hi", now, destCallsign: cs, destUid: uid);
    await ingest.HandleAsync(new IngestCotCommand(reply, "plugin:my"), ct);
}`,
  users: `var users = ctx.Services.GetRequiredService<IAdminStore<User>>();
await users.AddAsync(new User { /* … */ }, ct);
// groups / GroupMember / UserChannel work the same way; then:
await ctx.RefreshChannelRoutingAsync(ct);`,
  zip: `{
  "id": "weather", "name": "Weather Overlay", "version": "1.0.0",
  "entryAssembly": "Weather.dll", "entryType": "Weather.WeatherPlugin",
  "sha256": "<hex SHA-256 of Weather.dll>",
  "settings": [ { "key": "apiKey", "label": "API key", "type": "password" } ]
}`,
};

export default function Development() {
  const [info, setInfo] = useState(null); // null = loading

  const load = async () => {
    const d = await getDevInfo();
    if (d) setInfo(d);
  };
  useEffect(() => { load(); }, []);

  const endpointCols = [
    { key: 'method', header: 'Method', render: (r) => <span className="chip chip--brand">{r.method}</span> },
    { key: 'path', header: 'Path', render: (r) => <span className="data-table__mono">{r.path}</span> },
    { key: 'plugin', header: 'Plugin', render: (r) => <span className="data-table__mono">{r.plugin}</span> },
    { key: 'requireAdmin', header: 'Auth', render: (r) => (r.requireAdmin ? <span className="chip chip--warn">admin</span> : <span className="chip chip--ok">token</span>) },
    { key: 'description', header: 'Description', render: (r) => r.description || '—' },
  ];

  const jobCols = [
    { key: 'name', header: 'Job', render: (r) => <span className="data-table__mono">{r.name}</span> },
    { key: 'kind', header: 'Kind', render: (r) => <span className="data-table__mono">{r.kind}</span> },
    { key: 'enabled', header: 'Enabled', render: (r) => (r.enabled ? <span className="chip chip--ok">on</span> : <span className="chip chip--off">off</span>) },
    { key: 'intervalMinutes', header: 'Every (min)', num: true, render: (r) => r.intervalMinutes },
    { key: 'lastResult', header: 'Last result', render: (r) => r.lastResult || '—' },
  ];

  const caps = info?.capabilities ?? [];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Development</h1>
        <div className="page-head__sub">
          Plugin SDK reference &amp; live registrations · SDK {info?.sdkVersion ?? '…'}
        </div>
      </div>

      <Panel title="Build a plugin">
        <p className="note">
          A plugin implements <code>IFtPlugin</code> and is a long-running service: started when enabled,
          stopped when disabled. It talks to the server through <code>IPluginContext</code> — four first-class
          helpers plus <code>Services</code>, the host's DI container, where most capability comes from.
          The full guide is <code>docs/PLUGIN-DEVELOPMENT.md</code>; the runnable reference is the built-in
          <strong> Example Plugin</strong> (<code>ExamplePlugin.cs</code>) — enable it under Plugins to watch it work.
        </p>
        <Code>{SNIPPETS.skeleton}</Code>
      </Panel>

      <Panel title="Capabilities">
        <p className="note">Everything a plugin can do, and the SDK member or host service that powers it.</p>
        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(320px, 1fr))', gap: 12 }}>
          {caps.map((c) => (
            <div key={c.key} className="panel" style={{ margin: 0, padding: 14 }}>
              <div style={{ fontWeight: 600, marginBottom: 4 }}>{c.title}</div>
              <div className="panel__note" style={{ marginBottom: 8 }}>{c.summary}</div>
              <code style={{ fontSize: 12 }}>{c.via}</code>
            </div>
          ))}
          {caps.length === 0 && <span className="panel__note">Loading capability catalogue…</span>}
        </div>
      </Panel>

      <Panel title="HTTP endpoints">
        <p className="note">
          <code>ctx.MapEndpoint(...)</code> serves REST at <code>/api/plugins/&#123;id&#125;/x/&#123;route&#125;</code>.
          The <code>/api/</code> prefix already requires a valid token; <code>RequireAdmin</code> restricts to admins.
          Handlers are host-neutral (<code>PluginHttpRequest</code> → <code>PluginHttpResponse</code>) and unregister on stop.
        </p>
        <Code>{SNIPPETS.endpoint}</Code>
      </Panel>

      <Panel title={`Registered plugin endpoints · ${info?.pluginEndpoints?.length ?? 0}`}>
        <DataTable columns={endpointCols} rows={info?.pluginEndpoints} empty="No plugin has registered an endpoint. Enable the Example Plugin to see three." />
      </Panel>

      <Panel title="Scheduled jobs">
        <Code>{SNIPPETS.job}</Code>
      </Panel>

      <Panel title={`Registered plugin jobs · ${info?.pluginJobs?.length ?? 0}`}>
        <DataTable columns={jobCols} rows={info?.pluginJobs} empty="No plugin jobs registered yet." />
      </Panel>

      <Panel title="Update the map (CoT)">
        <p className="note">
          Build CoT with <code>CotFactory</code> and hand it to the ingest handler — it's persisted and fanned out
          to TAK clients and the web map like device traffic. Builders: marker, shape, circle, geochat, delete, casevac.
        </p>
        <Code>{SNIPPETS.map}</Code>
      </Panel>

      <Panel title="Comms — send &amp; receive chat">
        <p className="note">Subscribe to <code>ICotBroker</code> to read the live stream; ingest a GeoChat to send a broadcast or DM.</p>
        <Code>{SNIPPETS.comms}</Code>
      </Panel>

      <Panel title="Users, groups &amp; access">
        <p className="note">
          Every account entity is an <code>IAdminStore&lt;T&gt;</code> with full CRUD (<code>User</code>, <code>Group</code>,
          <code>GroupMember</code>, <code>UserChannel</code>). Refresh routing after membership changes.
        </p>
        <Code>{SNIPPETS.users}</Code>
      </Panel>

      <Panel title="Packaging an uploaded .zip">
        <p className="note">
          Compile a class library referencing <code>FrostTak.Plugins</code>, then zip the DLL with a <code>plugin.json</code>.
          The loader checks the id slug, the entry type, and the assembly's SHA-256. Don't ship <code>FrostTak.*</code> /
          <code>Microsoft.*</code> / <code>System.*</code> — they resolve from the host. Upload under Plugins (64 MB cap).
        </p>
        <Code>{SNIPPETS.zip}</Code>
      </Panel>
    </>
  );
}
