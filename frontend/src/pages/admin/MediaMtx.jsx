// MediaMTX Manager: live streams on the video gateway + manager settings.
// FT-TAK accounts authorize every publish/read; a live stream auto-registers
// as a video feed (MediaMtxSyncService polls the control API). Auto-publish
// broadcasts a newly-live, positioned feed to a channel so the whole team gets
// it.
//   GET /api/mediamtx/paths      live streams
//   GET/PUT /api/mediamtx/settings  { enabled, autoPublish, channel }

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { getMediaMtxPaths, getMediaMtxSettings, saveMediaMtxSettings, getChannels } from '../../api.js';

const fmtBytes = (n) => {
  const v = Number(n) || 0;
  if (v < 1024) return `${v} B`;
  if (v < 1024 * 1024) return `${(v / 1024).toFixed(0)} KB`;
  if (v < 1024 * 1024 * 1024) return `${(v / 1024 / 1024).toFixed(1)} MB`;
  return `${(v / 1024 / 1024 / 1024).toFixed(2)} GB`;
};

export default function MediaMtx() {
  const [paths, setPaths] = useState(null);
  const [settings, setSettings] = useState(null);
  const [channels, setChannels] = useState([]);
  const [feedback, setFeedback] = useState(null);
  const [saving, setSaving] = useState(false);

  useEffect(() => {
    let alive = true;
    const load = async () => {
      const p = await getMediaMtxPaths();
      if (alive && p) setPaths(p);
    };
    load();
    const timer = setInterval(load, 5000);
    getMediaMtxSettings().then((s) => alive && s && setSettings(s));
    getChannels().then((c) => alive && Array.isArray(c) && setChannels(c.map((x) => x.name ?? x).filter(Boolean)));
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, []);

  const save = async (patch) => {
    const next = { ...(settings ?? { enabled: true, autoPublish: false, channel: null }), ...patch };
    setSettings(next);
    setSaving(true);
    setFeedback(null);
    const res = await saveMediaMtxSettings(next);
    setSaving(false);
    if (!res.ok) setFeedback({ ok: false, msg: res.body?.error || `Save failed (HTTP ${res.status || '—'}).` });
    else setFeedback({ ok: true, msg: 'Saved.' });
  };

  const liveCount = paths?.filter((p) => p.ready).length ?? 0;

  const columns = [
    { key: 'name', header: 'Stream', render: (p) => <span className="data-table__mono">{p.name}</span> },
    {
      key: 'ready',
      header: 'State',
      render: (p) => (
        <span className={`chip ${p.ready ? 'chip--ok' : 'chip--off'}`}>
          <span className="chip__dot" />
          {p.ready ? 'LIVE' : 'IDLE'}
        </span>
      ),
    },
    { key: 'source', header: 'Source', render: (p) => p.sourceType || '—' },
    { key: 'readers', header: 'Viewers', render: (p) => p.readers ?? 0 },
    { key: 'bytes', header: 'Received', render: (p) => fmtBytes(p.bytesReceived) },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">MediaMTX Manager</h1>
        <div className="page-head__sub">Video gateway · {liveCount} live</div>
      </div>

      <Panel title="Gateway settings">
        <div className="form" style={{ gap: 14 }}>
          <label className="toggle-row" style={{ display: 'flex', gap: 10, alignItems: 'center' }}>
            <input
              type="checkbox"
              checked={settings?.enabled ?? true}
              onChange={(e) => save({ enabled: e.target.checked })}
            />
            <span>
              <b>Sync live streams to feeds</b>
              <span className="page-head__sub"> — a stream published to the gateway appears as a video feed automatically.</span>
            </span>
          </label>

          <label className="toggle-row" style={{ display: 'flex', gap: 10, alignItems: 'center' }}>
            <input
              type="checkbox"
              checked={settings?.autoPublish ?? false}
              onChange={(e) => save({ autoPublish: e.target.checked })}
            />
            <span>
              <b>Auto-publish new feeds to clients</b>
              <span className="page-head__sub"> — broadcast a newly-live, positioned feed to every TAK client on the channel below.</span>
            </span>
          </label>

          <label className="toggle-row" style={{ display: 'flex', gap: 10, alignItems: 'center' }}>
            <input
              type="checkbox"
              checked={settings?.record ?? false}
              onChange={(e) => save({ record: e.target.checked })}
            />
            <span>
              <b>Record all streams</b>
              <span className="page-head__sub"> — every live stream is recorded on the server. Files appear in the Video tool's Recordings tab and the <a href="/admin/recordings">Video Recordings</a> page (play / download / delete there).</span>
            </span>
          </label>

          <label className="field" style={{ maxWidth: 320 }}>
            <span className="field__label">Broadcast channel</span>
            <select
              className="field__input"
              value={settings?.channel ?? ''}
              onChange={(e) => save({ channel: e.target.value || null })}
            >
              <option value="">Default (all)</option>
              {channels.map((c) => <option key={c} value={c}>{c}</option>)}
            </select>
          </label>

          {feedback && (
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {saving ? 'Saving…' : feedback.msg}
            </span>
          )}
        </div>
      </Panel>

      <Panel title={`Live streams · ${liveCount}`}>
        <DataTable columns={columns} rows={paths} empty="No streams on the gateway." />
        <p className="note" style={{ marginTop: 12 }}>
          Publish with any FT-TAK account:{' '}
          <code className="data-table__mono">rtsp://&lt;user&gt;:&lt;password&gt;@{window.location.hostname}:8554/&lt;name&gt;</code>
        </p>
      </Panel>
    </>
  );
}
