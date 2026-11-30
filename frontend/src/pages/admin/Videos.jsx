// Video Streams: register stream endpoints that surface in ATAK's video list
// (via /Marti/vcm) and — when positioned — as camera markers on every map.
// Browser-playable protocols (hls/https) get an inline player; rtsp/rtmp can't
// play in a browser, so we offer the copy-URL path.
//   GET    /api/videos
//   POST   /api/videos        { alias, address, protocol?, port?, path?, roverPort?, rtspReliable?, networkTimeout?, bufferTime?, lat?, lon?, active? }
//   PUT    /api/videos/{id}   (same body; null = unchanged, clearPosition takes it off the map)
//   DELETE /api/videos/{id}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { getVideos, createVideo, updateVideo, deleteVideo } from '../../api.js';
import { coord } from '../../format.js';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
// Share the operator video wall's player: it lazy-loads hls.js for HLS (native
// <video src> only plays HLS in Safari) and resolves the gateway's same-origin
// /hls/ proxy + bearer gating — a raw <video src={v.url}> never loaded here.
import { StreamPlayer, playbackUrl } from '../../components/VideoTool.jsx';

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
  networkTimeout: '',
  bufferTime: '',
  lat: '',
  lon: '',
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
  const [editingId, setEditingId] = useState(null); // stream id being edited
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [playing, setPlaying] = useState(null); // stream id with the inline player open
  const confirm = useConfirm();

  const load = async () => {
    const v = await getVideos();
    if (v) setVideos(v);
  };

  useEffect(() => {
    load();
  }, []);

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v }));

  const startEdit = (v) => {
    setEditingId(v.id);
    setFeedback(null);
    setForm({
      alias: v.alias ?? '',
      protocol: v.protocol ?? 'rtsp',
      address: v.address ?? '',
      port: v.port ?? '',
      path: v.path ?? '',
      roverPort: v.roverPort ?? '',
      rtspReliable: !!v.rtspReliable,
      networkTimeout: v.networkTimeout ?? '',
      bufferTime: v.bufferTime ?? '',
      lat: v.lat ?? '',
      lon: v.lon ?? '',
    });
  };

  const cancelEdit = () => {
    setEditingId(null);
    setForm(EMPTY_FORM);
    setFeedback(null);
  };

  const submit = async (e) => {
    e.preventDefault();
    if (!form.alias.trim() || !form.address.trim()) return;
    const hasPos = form.lat !== '' && form.lon !== '';
    setBusy(true);
    setFeedback(null);
    const body = {
      alias: form.alias.trim(),
      protocol: form.protocol,
      address: form.address.trim(),
      path: form.path.trim() || undefined,
      port: form.port === '' ? undefined : Number(form.port),
      // On edit, a blanked rover port must CLEAR the stored value — the PUT
      // merge treats absent as "keep", and the server unsets negatives.
      roverPort: form.roverPort === '' ? (editingId ? -1 : undefined) : Number(form.roverPort),
      rtspReliable: form.rtspReliable,
      networkTimeout: form.networkTimeout === '' ? undefined : Number(form.networkTimeout),
      bufferTime: form.bufferTime === '' ? undefined : Number(form.bufferTime),
      lat: hasPos ? Number(form.lat) : undefined,
      lon: hasPos ? Number(form.lon) : undefined,
      // Editing with the position cleared takes the feed off the map.
      clearPosition: editingId != null && !hasPos ? true : undefined,
    };
    const res = editingId ? await updateVideo(editingId, body) : await createVideo(body);
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `${editingId ? 'Saved' : 'Registered'} ${res.body?.alias || form.alias}.` });
      setForm(EMPTY_FORM);
      setEditingId(null);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const toggleActive = async (v) => {
    await updateVideo(v.id, { active: !v.active });
    load();
  };

  const remove = async (v) => {
    if (!(await confirm(`Delete stream ${v.alias || v.id}?`))) return;
    if (playing === v.id) setPlaying(null);
    if (editingId === v.id) cancelEdit();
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
      key: 'position',
      header: 'Position',
      render: (v) => (v.lat != null ? <span className="data-table__mono">{coord(v.lat, v.lon)}</span> : '—'),
    },
    {
      key: 'active',
      header: 'Active',
      render: (v) => (
        <button
          type="button"
          className={`chip ${v.active ? 'chip--ok' : 'chip--off'}`}
          style={{ cursor: 'pointer', border: 'none' }}
          title={v.active ? 'Listed to ATAK — click to idle' : 'Idle — click to activate'}
          onClick={() => toggleActive(v)}
        >
          {v.active ? 'active' : 'idle'}
        </button>
      ),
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
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => startEdit(v)}>Edit</button>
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
        <div className="page-head__sub">Feeds surfaced to ATAK&apos;s video manager and the operator map</div>
      </div>

      <Panel title={editingId ? `Edit Stream · ${form.alias || editingId}` : 'Register Stream'}>
        <p className="panel__note">
          Registered streams appear in ATAK&apos;s video list automatically via /Marti/vcm.
          A stream with a position also shows as a camera marker on the operator map and in ATAK.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Alias" value={form.alias} onChange={set('alias')} placeholder="UAV-1 Feed" required />
          <SelectField label="Protocol" value={form.protocol} onChange={set('protocol')} options={PROTOCOLS} />
          <Field label="Address (host)" value={form.address} onChange={set('address')} placeholder="192.168.1.50" required />
          <Field label="Port" value={form.port} onChange={set('port')} placeholder="8554" />
          <Field label="Path" value={form.path} onChange={set('path')} placeholder="/stream1" />
          <Field label="Rover port (optional)" value={form.roverPort} onChange={set('roverPort')} placeholder="—" />
          <Field label="Network timeout (ms)" value={form.networkTimeout} onChange={set('networkTimeout')} placeholder="10000" />
          <Field label="Buffer time (ms)" value={form.bufferTime} onChange={set('bufferTime')} placeholder="-1" />
          <Field label="Latitude (optional)" value={form.lat} onChange={set('lat')} placeholder="52.37" />
          <Field label="Longitude (optional)" value={form.lon} onChange={set('lon')} placeholder="4.89" />
          <CheckField label="RTSP reliable (TCP)" checked={form.rtspReliable} onChange={set('rtspReliable')} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.alias.trim() || !form.address.trim()}>
              {busy ? 'Saving…' : editingId ? 'Save Stream' : 'Register Stream'}
            </button>
            {editingId && (
              <button className="btn btn--ghost" type="button" onClick={cancelEdit}>Cancel</button>
            )}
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
          <StreamPlayer url={playbackUrl(playingStream)} protocol={playingStream.protocol} muted={false} />
          <p className="note">
            If playback fails, the browser may not support this stream — copy the URL and open it in ATAK or VLC.
          </p>
        </Panel>
      )}
    </>
  );
}
