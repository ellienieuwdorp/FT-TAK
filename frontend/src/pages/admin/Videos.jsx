// Video Streams: register stream endpoints that surface in ATAK's video list
// (via /Marti/vcm). Browser-playable protocols (hls/https) get an inline
// player; rtsp/rtmp can't play in a browser, so we offer the copy-URL path.
//   GET    /api/videos
//   POST   /api/videos   { alias, address, protocol?, port?, path?, roverPort?, rtspReliable? }
//   DELETE /api/videos/{id}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { getVideos, createVideo, deleteVideo } from '../../api.js';
import { dateTime } from '../../format.js';

const PROTOCOLS = [
  { value: 'rtsp', label: 'RTSP' },
  { value: 'rtmp', label: 'RTMP' },
  { value: 'hls', label: 'HLS' },
  { value: 'https', label: 'HTTPS' },
];

const BROWSER_PLAYABLE = new Set(['hls', 'https']);

const EMPTY_FORM = {
  alias: '',
  protocol: 'rtsp',
  address: '',
  port: '',
  path: '',
  roverPort: '',
  rtspReliable: false,
};

function copy(text) {
  try {
    navigator.clipboard?.writeText(text);
  } catch {
    /* clipboard unavailable (insecure context) */
  }
}

export default function Videos() {
  const [videos, setVideos] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [playing, setPlaying] = useState(null); // stream id with the inline player open

  const load = async () => {
    const v = await getVideos();
    if (v) setVideos(v);
  };

  useEffect(() => {
    load();
  }, []);

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v }));

  const submit = async (e) => {
    e.preventDefault();
    if (!form.alias.trim() || !form.address.trim()) return;
    setBusy(true);
    setFeedback(null);
    const body = {
      alias: form.alias.trim(),
      protocol: form.protocol,
      address: form.address.trim(),
      path: form.path.trim() || undefined,
      port: form.port === '' ? undefined : Number(form.port),
      roverPort: form.roverPort === '' ? undefined : Number(form.roverPort),
      rtspReliable: form.rtspReliable,
    };
    const res = await createVideo(body);
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Registered ${res.body?.alias || form.alias}.` });
      setForm(EMPTY_FORM);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (v) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Delete stream ${v.alias || v.id}?`)) return;
    if (playing === v.id) setPlaying(null);
    await deleteVideo(v.id);
    load();
  };

  const columns = [
    { key: 'alias', header: 'Alias', render: (v) => <span className="data-table__mono">{v.alias || '—'}</span> },
    { key: 'protocol', header: 'Protocol', render: (v) => <span className="chip chip--brand">{(v.protocol || '—').toUpperCase()}</span> },
    {
      key: 'url',
      header: 'URL',
      render: (v) => (
        <span className="video-url">
          <span className="data-table__mono" title={v.url}>{v.url}</span>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => copy(v.url)}>Copy</button>
        </span>
      ),
    },
    {
      key: 'active',
      header: 'Active',
      render: (v) => <span className={`chip ${v.active ? 'chip--ok' : 'chip--off'}`}>{v.active ? 'active' : 'idle'}</span>,
    },
    {
      key: 'actions',
      header: '',
      render: (v) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          {BROWSER_PLAYABLE.has(v.protocol) ? (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setPlaying((p) => (p === v.id ? null : v.id))}>
              {playing === v.id ? 'Close' : 'Play'}
            </button>
          ) : (
            <span className="video-note" title="RTSP/RTMP can't play in a browser">Plays in ATAK / VLC</span>
          )}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(v)}>Delete</button>
        </div>
      ),
    },
  ];

  const playingStream = (videos ?? []).find((v) => v.id === playing);

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Video Streams</h1>
        <div className="page-head__sub">Feeds surfaced to ATAK&apos;s video manager</div>
      </div>

      <Panel title="Register Stream">
        <p className="panel__note">
          Registered streams appear in ATAK&apos;s video list automatically via /Marti/vcm.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Alias" value={form.alias} onChange={set('alias')} placeholder="UAV-1 Feed" required />
          <SelectField label="Protocol" value={form.protocol} onChange={set('protocol')} options={PROTOCOLS} />
          <Field label="Address (host)" value={form.address} onChange={set('address')} placeholder="192.168.1.50" required />
          <Field label="Port" value={form.port} onChange={set('port')} placeholder="8554" />
          <Field label="Path" value={form.path} onChange={set('path')} placeholder="/stream1" />
          <Field label="Rover port (optional)" value={form.roverPort} onChange={set('roverPort')} placeholder="—" />
          <CheckField label="RTSP reliable (TCP)" checked={form.rtspReliable} onChange={set('rtspReliable')} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.alias.trim() || !form.address.trim()}>
              {busy ? 'Registering…' : 'Register Stream'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title={`Streams · ${videos?.length ?? 0}`}>
        <DataTable columns={columns} rows={videos} rowKey={(v) => v.id} empty="No streams registered." />
      </Panel>

      {playingStream && (
        <Panel title={`Preview · ${playingStream.alias || playingStream.url}`}>
          <video className="video-player" src={playingStream.url} controls autoPlay>
            <track kind="captions" />
          </video>
          <p className="note">
            If playback fails, the browser may not support this stream — copy the URL and open it in ATAK or VLC.
          </p>
        </Panel>
      )}
    </>
  );
}
