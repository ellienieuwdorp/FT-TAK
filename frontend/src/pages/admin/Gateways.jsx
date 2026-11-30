// CoT Gateways: remotely-managed edge daemons that bridge an external source
// (first type: Meshtastic radio) into FT-TAK as CoT. Create one here → it mints
// a dedicated API key and a one-shot `curl … | sudo sh` install command; the
// daemon then registers, heartbeats, and polls its config (connection mode,
// device path, channel, …) which you edit below. See docs/cot-gateway.md.
//   GET    /api/gateways
//   POST   /api/gateways   { name, type }  → { gateway, apiKey (once), installCommand }
//   PUT    /api/gateways/{id}  { name?, enabled?, config? }
//   DELETE /api/gateways/{id}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getGateways, createGateway, updateGateway, deleteGateway,
  getGatewayReleases, setGatewaySettings, upgradeGateways, reinstallGateway, getGatewayLog,
} from '../../api.js';
import { relativeTime } from '../../format.js';

const TYPES = [{ value: 'meshtastic', label: 'Meshtastic' }];

// Standard ATAK team colors + roles for the gateway's CoT __group.
const TEAM_OPTIONS = ['Cyan', 'Green', 'Red', 'Blue', 'Dark Blue', 'Magenta', 'White', 'Maroon',
  'Purple', 'Dark Green', 'Orange', 'Brown', 'Yellow', 'Teal'].map((t) => ({ value: t, label: t }));
const ROLE_OPTIONS = ['Team Member', 'Team Lead', 'HQ', 'Sniper', 'Medic', 'Forward Observer', 'RTO', 'K9']
  .map((r) => ({ value: r, label: r }));

const HEALTH_COLOR = {
  online: 'var(--status-ok, #35c3b0)',
  degraded: 'var(--status-warning, #e0a030)',
  offline: 'var(--status-fault, #ef4444)',
};

// Default remotely-managed config for a Meshtastic gateway (mirrors the daemon's
// own defaults and docs/cot-gateway.md). Edited per-gateway below.
const MESH_DEFAULT = {
  connection: 'usb',
  devicePath: '',
  tcpHost: '',
  tcpPort: 4403,
  channel: '',
  callsignPrefix: 'MESH-',
  cotType: 'a-f-G-U-C',
  groupName: 'Cyan',
  groupRole: 'Team Member',
  staleSeconds: 300,
  heartbeatSeconds: 30,
  configPollSeconds: 60,
  forwardText: true,
  lat: '',
  lon: '',
};

function copy(text) {
  try { navigator.clipboard?.writeText(text); } catch { /* insecure context */ }
}

function HealthDot({ health }) {
  return (
    <span style={{ display: 'inline-flex', alignItems: 'center', gap: 7 }}>
      <span style={{
        width: 9, height: 9, borderRadius: '50%',
        background: HEALTH_COLOR[health] || 'var(--status-fault, #ef4444)',
        boxShadow: health === 'online' ? `0 0 6px ${HEALTH_COLOR.online}` : 'none',
      }} />
      {health || 'unknown'}
    </span>
  );
}

export default function Gateways() {
  const [gateways, setGateways] = useState(null);
  const [name, setName] = useState('');
  const [type, setType] = useState('meshtastic');
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [created, setCreated] = useState(null); // { apiKey, installCommand } shown once
  const [editingId, setEditingId] = useState(null);
  const [cfg, setCfg] = useState(MESH_DEFAULT);
  const [editName, setEditName] = useState('');
  const [copied, setCopied] = useState(false);
  const [meta, setMeta] = useState(null); // { latest, autoUpdate, releases }
  const [editTarget, setEditTarget] = useState(''); // per-gateway version pin (Configure panel)
  const [logsFor, setLogsFor] = useState(null); // gateway { id, name } whose log panel is open
  const [gwLogText, setGwLogText] = useState('');
  const [gwLogMeta, setGwLogMeta] = useState(null); // { exists, bytes, truncated }
  const confirm = useConfirm();

  const load = async () => {
    const g = await getGateways();
    if (Array.isArray(g)) setGateways(g);
  };

  useEffect(() => {
    load();
    getGatewayReleases().then((m) => { if (m) setMeta(m); });
    // Live refresh on heartbeat (App re-announces hub 'gateway' on this event)
    // plus a slow poll so health flips to offline without a push.
    const onChange = () => load();
    window.addEventListener('fttak:gateways-changed', onChange);
    const t = setInterval(load, 10000);
    return () => { window.removeEventListener('fttak:gateways-changed', onChange); clearInterval(t); };
  }, []);

  // Live-tail the open gateway's pushed daemon log (polls while the panel is open).
  useEffect(() => {
    if (!logsFor) { setGwLogText(''); setGwLogMeta(null); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getGatewayLog(logsFor.id);
      if (cancelled || !r) return;
      setGwLogText(r.log || '');
      setGwLogMeta({ exists: r.exists, bytes: r.bytes, truncated: r.truncated });
    };
    pull();
    const timer = setInterval(pull, 3000);
    return () => { cancelled = true; clearInterval(timer); };
  }, [logsFor]);

  const toggleAutoUpdate = async (next) => {
    const res = await setGatewaySettings({ autoUpdate: next });
    if (res.ok) setMeta((m) => ({ ...(m || {}), autoUpdate: next }));
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not change auto-update.' });
  };

  const upgradeAll = async () => {
    if (!(await confirm('Upgrade ALL gateways to the latest release? Each self-updates on its next poll.'))) return;
    const res = await upgradeGateways({ version: 'latest' });
    if (res.ok) { setFeedback({ ok: true, msg: `Upgrading ${res.body?.updated ?? 'all'} gateway(s) to latest.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Upgrade failed.' });
  };

  const upgradeOne = async (g) => {
    const res = await upgradeGateways({ ids: [g.id], version: 'latest' });
    if (res.ok) { setFeedback({ ok: true, msg: `${g.name}: upgrading to latest on next poll.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Upgrade failed.' });
  };

  // Re-reveal the install command + key for an existing gateway, so a host can
  // be re-provisioned without creating a new gateway (shown in the same panel).
  const reinstall = async (g) => {
    const res = await reinstallGateway(g.id);
    if (res.ok) setCreated({ apiKey: res.body?.apiKey, installCommand: res.body?.installCommand, name: g.name });
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not generate a reinstall command.' });
  };

  const create = async (e) => {
    e.preventDefault();
    if (!name.trim() || busy) return;
    setBusy(true);
    setFeedback(null);
    const res = await createGateway({ name: name.trim(), type });
    setBusy(false);
    if (res.ok) {
      setCreated({ apiKey: res.body?.apiKey, installCommand: res.body?.installCommand, name: name.trim() });
      setName('');
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const startConfig = (g) => {
    setEditingId(g.id);
    setEditName(g.name || '');
    setCfg({ ...MESH_DEFAULT, ...(g.config || {}) });
    setEditTarget(g.targetVersion || '');
    setFeedback(null);
  };

  const cancelConfig = () => { setEditingId(null); setCfg(MESH_DEFAULT); };

  const setC = (k) => (v) => setCfg((c) => ({ ...c, [k]: v }));

  const saveConfig = async (e) => {
    e.preventDefault();
    setBusy(true);
    const body = {
      name: editName.trim() || undefined,
      // Self-update pin: '' clears it, 'latest' tracks newest, else a tag.
      targetVersion: editTarget,
      config: {
        ...cfg,
        tcpPort: Number(cfg.tcpPort) || 4403,
        staleSeconds: Number(cfg.staleSeconds) || 300,
        heartbeatSeconds: Number(cfg.heartbeatSeconds) || 30,
        configPollSeconds: Number(cfg.configPollSeconds) || 60,
        channel: cfg.channel?.trim() || null,
        // Location = where this gateway sits; the server publishes it as a map
        // marker on the _gateways_ channel (green online / grey offline). Blank
        // = not on the map.
        lat: cfg.lat === '' || cfg.lat == null ? null : Number(cfg.lat),
        lon: cfg.lon === '' || cfg.lon == null ? null : Number(cfg.lon),
      },
    };
    const res = await updateGateway(editingId, body);
    setBusy(false);
    if (res.ok) { setFeedback({ ok: true, msg: 'Config saved — the gateway applies it on its next poll.' }); setEditingId(null); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Save failed.' });
  };

  const toggleEnabled = async (g) => { await updateGateway(g.id, { enabled: !g.enabled }); load(); };

  const remove = async (g) => {
    if (!(await confirm(`Delete gateway ${g.name}? This revokes its API key.`))) return;
    if (editingId === g.id) cancelConfig();
    await deleteGateway(g.id);
    load();
  };

  const columns = [
    { key: 'name', header: 'Name', render: (g) => <span className="data-table__mono">{g.name}</span> },
    { key: 'type', header: 'Type', render: (g) => <span className="chip chip--brand">{(g.type || '—').toUpperCase()}</span> },
    { key: 'health', header: 'Health', render: (g) => <HealthDot health={g.health} /> },
    {
      key: 'nodes', header: 'Nodes',
      render: (g) => (g.status?.nodes != null ? g.status.nodes : '—'),
    },
    {
      key: 'lastHeartbeat', header: 'Last beat',
      render: (g) => (g.lastHeartbeat ? relativeTime(g.lastHeartbeat) : 'never'),
    },
    {
      key: 'version', header: 'Version',
      render: (g) => (
        <div>
          <span className="data-table__mono">{g.version || '—'}</span>
          {g.targetVersion === 'hold' ? (
            <span className="chip" style={{ marginLeft: 6 }}>frozen</span>
          ) : g.targetVersion && g.targetVersion !== g.version ? (
            <span className="chip" style={{ marginLeft: 6 }}>→ {g.targetVersion}</span>
          ) : null}
          {g.status?.update && (
            <div className="panel__note" style={{ margin: '2px 0 0' }}>{g.status.update}</div>
          )}
        </div>
      ),
    },
    {
      key: 'enabled', header: 'Enabled',
      render: (g) => (
        <button type="button" className={`chip ${g.enabled ? 'chip--ok' : 'chip--off'}`}
          style={{ cursor: 'pointer', border: 'none' }} onClick={() => toggleEnabled(g)}>
          {g.enabled ? 'on' : 'paused'}
        </button>
      ),
    },
    {
      key: 'actions', header: '',
      render: (g) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setLogsFor({ id: g.id, name: g.name })}>Logs</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => upgradeOne(g)}>Upgrade</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => reinstall(g)}>Reinstall</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => startConfig(g)}>Configure</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(g)}>Delete</button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">CoT Gateways</h1>
        <div className="page-head__sub">Remotely-managed edge daemons bridging mesh/radio nets into TAK as CoT</div>
      </div>

      <Panel title="Create Gateway">
        <p className="panel__note">
          Creating a gateway mints a dedicated API key and a one-shot install command. Run it on the
          gateway host (e.g. a Raspberry Pi with a Meshtastic radio) — the daemon registers, heartbeats,
          and pulls its settings from here. See <code>docs/cot-gateway.md</code>.
        </p>
        <form className="form" onSubmit={create}>
          <Field label="Name" value={name} onChange={setName} placeholder="Field mesh gateway" required />
          <SelectField label="Type" value={type} onChange={setType} options={TYPES} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !name.trim()}>
              {busy ? 'Creating…' : 'Create Gateway'}
            </button>
            {feedback && !editingId && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>
            )}
          </div>
        </form>
      </Panel>

      {created && (
        <Panel title={`Install · ${created.name}`}>
          <p className="panel__note">
            Run this once on the gateway host. It downloads and installs the daemon with this gateway&apos;s
            key baked in. The API key is shown here <strong>once</strong> — it is not recoverable later.
          </p>
          <div className="form" style={{ gap: 10 }}>
            <div>
              <div className="field__label">One-shot install</div>
              <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap' }}>
                <code className="data-table__mono" style={{ wordBreak: 'break-all', userSelect: 'all', flex: 1 }}>{created.installCommand}</code>
                <button type="button" className="btn btn--ghost btn--sm"
                  onClick={() => { copy(created.installCommand); setCopied(true); setTimeout(() => setCopied(false), 1500); }}>
                  {copied ? 'Copied ✓' : 'Copy'}
                </button>
              </div>
            </div>
            {created.apiKey && (
              <div>
                <div className="field__label">API key (store it now)</div>
                <code className="data-table__mono" style={{ wordBreak: 'break-all', userSelect: 'all' }}>{created.apiKey}</code>
              </div>
            )}
            <div className="form-actions">
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setCreated(null)}>Dismiss</button>
            </div>
          </div>
        </Panel>
      )}

      {editingId && (
        <Panel title={`Configure · ${(gateways ?? []).find((g) => g.id === editingId)?.name || editingId}`}>
          <p className="panel__note">These settings are pushed to the daemon — it reconnects on its next config poll.</p>
          <form className="form" onSubmit={saveConfig}>
            <Field label="Name" value={editName} onChange={setEditName} placeholder="Field mesh gateway" />
            <SelectField label="Connection" value={cfg.connection} onChange={setC('connection')}
              options={[{ value: 'usb', label: 'USB / serial' }, { value: 'tcp', label: 'TCP / network' }]} />
            {cfg.connection === 'usb' ? (
              <Field label="Device path (blank = auto-detect)" value={cfg.devicePath} onChange={setC('devicePath')} placeholder="/dev/ttyUSB0" />
            ) : (
              <>
                <Field label="TCP host" value={cfg.tcpHost} onChange={setC('tcpHost')} placeholder="192.168.1.50" />
                <Field label="TCP port" value={cfg.tcpPort} onChange={setC('tcpPort')} placeholder="4403" />
              </>
            )}
            <Field label="Channel (blank = broadcast)" value={cfg.channel} onChange={setC('channel')} placeholder="_MESH_" />
            <Field label="Callsign prefix" value={cfg.callsignPrefix} onChange={setC('callsignPrefix')} placeholder="MESH-" />
            <SelectField label="Team / group name" value={cfg.groupName} onChange={setC('groupName')} options={TEAM_OPTIONS} />
            <SelectField label="Group role" value={cfg.groupRole} onChange={setC('groupRole')} options={ROLE_OPTIONS} />
            <Field label="CoT stale (seconds)" value={cfg.staleSeconds} onChange={setC('staleSeconds')} placeholder="300" />
            <Field label="Heartbeat (seconds)" value={cfg.heartbeatSeconds} onChange={setC('heartbeatSeconds')} placeholder="30" />
            <Field label="Config poll (seconds)" value={cfg.configPollSeconds} onChange={setC('configPollSeconds')} placeholder="60" />
            <Field label="Location latitude (blank = off the map)" value={cfg.lat} onChange={setC('lat')} placeholder="52.37" />
            <Field label="Location longitude" value={cfg.lon} onChange={setC('lon')} placeholder="4.89" />
            <CheckField label="Forward Meshtastic text as GeoChat" checked={cfg.forwardText} onChange={setC('forwardText')} />
            <SelectField
              label="Target version (self-update)" value={editTarget} onChange={setEditTarget}
              options={[
                { value: '', label: 'Follow fleet auto-update setting' },
                { value: 'hold', label: 'Freeze — never auto-update' },
                { value: 'latest', label: `Always latest${meta?.latest ? ` (now ${meta.latest})` : ''}` },
                ...((meta?.releases) || []).map((r) => ({ value: r.tag, label: r.tag + (r.prerelease ? ' (pre-release)' : '') })),
              ]} />
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy}>{busy ? 'Saving…' : 'Save Config'}</button>
              <button className="btn btn--ghost" type="button" onClick={cancelConfig}>Cancel</button>
              {feedback && editingId && (
                <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>
              )}
            </div>
          </form>
        </Panel>
      )}

      {logsFor && (
        <Panel title={`Logs · ${logsFor.name}`}>
          <div className="form" style={{ gap: 8 }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
              <span className="panel__note" style={{ margin: 0 }}>Live daemon log the gateway streams up (newest first).</span>
              <span style={{ flex: 1 }} />
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setLogsFor(null)}>Close</button>
            </div>
            <pre style={{
              maxHeight: 340, overflow: 'auto', margin: 0, padding: 10, borderRadius: 6,
              background: 'rgba(0,0,0,0.35)', fontSize: 12, lineHeight: 1.45,
              whiteSpace: 'pre-wrap', wordBreak: 'break-word',
            }}>
              {gwLogText
                ? gwLogText.split('\n').reverse().join('\n')
                : (gwLogMeta && !gwLogMeta.exists
                  ? 'No logs yet — this gateway hasn’t pushed any. It needs a log-streaming daemon (v0.3.0+); hit Upgrade and wait for its next push.'
                  : 'Loading…')}
              {gwLogText && gwLogMeta?.truncated ? '\n— older output truncated (last 256 KB) —' : ''}
            </pre>
          </div>
        </Panel>
      )}

      <Panel title="Software updates">
        <p className="panel__note">
          Gateways self-update to a target release — the daemon downloads the matching binary, verifies its
          SHA256, and restarts — on their next config poll. Pin a version per-gateway under Configure, or track
          the latest across the whole fleet here.
        </p>
        <div className="form" style={{ gap: 10 }}>
          <CheckField
            label={`Auto-update: gateways without a pin track the latest release${meta?.latest ? ` (currently ${meta.latest})` : ''}`}
            checked={!!meta?.autoUpdate} onChange={toggleAutoUpdate} />
          <div className="form-actions">
            <button type="button" className="btn btn--ghost btn--sm" onClick={upgradeAll} disabled={!gateways?.length}>
              Upgrade all to latest
            </button>
            {meta?.latest
              ? <span className="panel__note" style={{ margin: 0 }}>Latest release: <code>{meta.latest}</code></span>
              : <span className="panel__note" style={{ margin: 0 }}>Release list unavailable (GitHub unreachable).</span>}
          </div>
        </div>
      </Panel>

      <Panel title={`Gateways · ${gateways?.length ?? 0}`}>
        <DataTable columns={columns} rows={gateways} rowKey={(g) => g.id} empty="No gateways yet. Create one above." />
      </Panel>
    </>
  );
}
