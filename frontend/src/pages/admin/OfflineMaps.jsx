// Offline Maps — the composer: draw/enter ONE area, then tick the layers to
// bundle (base map tiles + zoom range, DTED elevation, 3D-building package,
// image overlays). The server runs each layer over the shared bbox and bundles
// every produced artifact into ONE ATAK data package; each download shows a
// content label of exactly what's inside. The layer form itself is shared with
// the operator map's "Download new area" popup — see OfflinePackageForm.jsx.
//   GET    /api/offlinemaps                     (sources, caps, jobs)
//   POST   /api/offlinemaps/compose[/estimate]  (the composer)
//   POST   /api/offlinemaps/{id}/cancel | /package | /mission
//   GET    /api/offlinemaps/{id}/file           (base-tiles MBTiles)
//   DELETE /api/offlinemaps/{id}
// "Make ATAK map" in Map Studio / the Elevation map tool deep-link here with a
// bbox prefilled.

import { useEffect, useRef, useState } from 'react';
import { useLocation } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import OfflinePackageForm, { mb } from '../../components/OfflinePackageForm.jsx';
import {
  getOfflineMaps,
  cancelOfflineMap,
  deleteOfflineMap,
  packageOfflineMap,
  attachOfflineMapToMission,
  downloadOfflineMap,
  uploadOfflineMap,
  getMissions,
} from '../../api.js';
import { dateTime } from '../../format.js';

const EMPTY_BBOX = { minLat: '', minLon: '', maxLat: '', maxLon: '' };

// Content chip per finished/failed layer — green = in the package, red = failed,
// amber = building, grey = queued.
const CHIP_CLASS = { done: 'chip--ok', running: 'chip--warn', failed: 'chip--fault', pending: 'chip--off', skipped: 'chip--off' };

function chipLabel(ing) {
  if (ing.type === 'tiles') return `Tiles z${ing.minZoom}–${ing.maxZoom}`;
  if (ing.type === 'dted') return `DTED${ing.level}`;
  if (ing.type === 'buildings') return 'Buildings';
  if (ing.type === 'overlay') return ing.label || 'Overlay';
  return ing.type;
}

export default function OfflineMaps() {
  const [jobs, setJobs] = useState(null);
  const [missions, setMissions] = useState([]);
  const [bboxForm, setBboxForm] = useState(EMPTY_BBOX);
  const [feedback, setFeedback] = useState(null);
  const [upBusy, setUpBusy] = useState(false);
  const [attachFor, setAttachFor] = useState(null);
  const [attachSel, setAttachSel] = useState('');
  const [prefillName, setPrefillName] = useState('');
  const confirm = useConfirm();
  const pollRef = useRef(null);
  const upRef = useRef(null);
  const prefilled = useRef(false);
  const location = useLocation();

  const load = async () => {
    const r = await getOfflineMaps();
    if (!r) return;
    setJobs(r.jobs);
  };

  useEffect(() => {
    load();
    getMissions().then((m) => { if (Array.isArray(m)) setMissions(m); });
  }, []);

  // "Make ATAK map" (Map Studio) / the Elevation map tool deep-link here with a
  // bbox so the operator only ticks layers and builds.
  useEffect(() => {
    const p = location.state?.prefill;
    if (!p || prefilled.current) return;
    prefilled.current = true;
    setBboxForm((f) => ({
      minLat: p.minLat != null ? String(p.minLat) : f.minLat,
      minLon: p.minLon != null ? String(p.minLon) : f.minLon,
      maxLat: p.maxLat != null ? String(p.maxLat) : f.maxLat,
      maxLon: p.maxLon != null ? String(p.maxLon) : f.maxLon,
    }));
    if (p.name) setPrefillName(p.name);
    setFeedback({ ok: true, msg: `Area from Map Studio${p.name ? ` "${p.name}"` : ''} — tick the layers you want, then Build Package.` });
  }, [location.state]);

  // Poll while anything is queued/running so progress + content chips update.
  useEffect(() => {
    const active = (jobs ?? []).some((j) => j.status === 'queued' || j.status === 'running');
    clearInterval(pollRef.current);
    if (active) pollRef.current = setInterval(load, 3000);
    return () => clearInterval(pollRef.current);
  }, [jobs]);

  const setBbox = (k) => (v) => setBboxForm((f) => ({ ...f, [k]: v }));
  const bboxFilled = [bboxForm.minLat, bboxForm.minLon, bboxForm.maxLat, bboxForm.maxLon]
    .every((v) => v !== '' && Number.isFinite(Number(v)));
  const bbox = bboxFilled
    ? { minLat: Number(bboxForm.minLat), minLon: Number(bboxForm.minLon), maxLat: Number(bboxForm.maxLat), maxLon: Number(bboxForm.maxLon) }
    : null;

  const handleQueued = (body) => {
    setFeedback({ ok: true, msg: `Queued "${body.name}" — track it below.` });
    setBboxForm(EMPTY_BBOX);
    setPrefillName('');
    load();
  };

  const upload = async (e) => {
    const file = e.target.files?.[0];
    if (!file) return;
    setUpBusy(true);
    setFeedback(null);
    const res = await uploadOfflineMap(file);
    setUpBusy(false);
    if (upRef.current) upRef.current.value = '';
    if (res.ok) {
      setFeedback({ ok: true, msg: `Imported ${res.body.name} (${res.body.tilesTotal.toLocaleString()} tiles) — it's now a layer in the operator map.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Upload failed (HTTP ${res.status || '—'}).` });
    }
  };

  const publish = async (j) => {
    const res = await packageOfflineMap(j.id);
    setFeedback(res.ok
      ? { ok: true, msg: `Published as data package ${res.body.package.name} — devices get it via package sync.` }
      : { ok: false, msg: res.body?.error || 'Packaging failed.' });
    load();
  };

  const attachMission = async (j, mission) => {
    if (!mission) return;
    const res = await attachOfflineMapToMission(j.id, mission);
    setAttachFor(null);
    setAttachSel('');
    setFeedback(res.ok
      ? { ok: true, msg: `Added ${j.name} to mission ${res.body.mission} — subscribed devices pull it over sync.` }
      : { ok: false, msg: res.body?.error || 'Attach failed.' });
    load();
  };

  const remove = async (j) => {
    if (!(await confirm(`Delete offline package ${j.name}? The build artifacts are removed (any published data package stays).`))) return;
    await deleteOfflineMap(j.id);
    load();
  };

  const hasTiles = (j) => (j.ingredients?.some?.((i) => i.type === 'tiles') ?? !!j.source);

  const columns = [
    { key: 'name', header: 'Name', render: (j) => j.name },
    {
      key: 'area',
      header: 'Area',
      render: (j) => (
        <span className="data-table__mono" style={{ fontSize: 12 }}>
          {Number(j.minLat).toFixed(2)},{Number(j.minLon).toFixed(2)} → {Number(j.maxLat).toFixed(2)},{Number(j.maxLon).toFixed(2)}
        </span>
      ),
    },
    {
      key: 'contents',
      header: 'Contents',
      render: (j) => (
        (j.ingredients?.length)
          ? (
            <span style={{ display: 'inline-flex', gap: 4, flexWrap: 'wrap' }}>
              {j.ingredients.map((ing, i) => (
                <span key={i} className={`chip ${CHIP_CLASS[ing.status] || 'chip--off'}`} title={ing.error || undefined}>
                  {chipLabel(ing)}{ing.status === 'failed' ? ' ✕' : ''}
                </span>
              ))}
            </span>
          )
          : <span className="panel__note" style={{ margin: 0 }}>{j.contentLabel || '—'}</span>
      ),
    },
    {
      key: 'progress',
      header: 'Progress',
      render: (j) => {
        if (j.status === 'running' || j.status === 'queued') {
          const pct = j.tilesTotal > 0 ? `${Math.min(100, Math.round((j.tilesDone / j.tilesTotal) * 100))}%` : null;
          return [pct, j.stage].filter(Boolean).join(' · ') || 'queued';
        }
        return j.tilesFailed ? `${j.tilesFailed} tiles failed` : '';
      },
    },
    { key: 'size', header: 'Size', render: (j) => mb(j.sizeBytes) },
    {
      key: 'status',
      header: 'Status',
      render: (j) => (
        <span className={`chip ${j.status === 'done' ? 'chip--brand' : j.status === 'failed' ? 'chip--fault' : 'chip--off'}`} title={j.error || undefined}>
          {j.status}
        </span>
      ),
    },
    { key: 'created', header: 'Created', render: (j) => dateTime(j.createdAt) },
    {
      key: 'actions',
      header: '',
      render: (j) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end', flexWrap: 'wrap' }}>
          {(j.status === 'running' || j.status === 'queued') && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => cancelOfflineMap(j.id).then(load)}>
              Cancel
            </button>
          )}
          {j.status === 'done' && hasTiles(j) && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => downloadOfflineMap(j.id, j.name)}>
              .mbtiles
            </button>
          )}
          {j.status === 'done' && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => publish(j)}>
              {j.packageId ? 'Re-publish package' : 'Publish as data package'}
            </button>
          )}
          {j.status === 'done' && (attachFor === j.id ? (
            <span style={{ display: 'inline-flex', gap: 6, alignItems: 'center' }}>
              <select
                className="field__input"
                style={{ height: 30, padding: '0 6px', maxWidth: 170 }}
                value={attachSel}
                onChange={(e) => setAttachSel(e.target.value)}
              >
                <option value="">Select mission…</option>
                {missions.map((m) => <option key={m.id || m.name} value={m.name}>{m.name}</option>)}
              </select>
              <button type="button" className="btn btn--sm" disabled={!attachSel} onClick={() => attachMission(j, attachSel)}>
                Add
              </button>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => { setAttachFor(null); setAttachSel(''); }}>
                ✕
              </button>
            </span>
          ) : (
            <button
              type="button"
              className="btn btn--ghost btn--sm"
              disabled={missions.length === 0}
              title={missions.length === 0 ? 'No missions yet' : 'Publish (if needed) and add to a mission'}
              onClick={() => { setAttachFor(j.id); setAttachSel(''); }}
            >
              Add to mission
            </button>
          ))}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(j)}>
            Delete
          </button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Offline Maps</h1>
        <div className="page-head__sub">Build one combined package for an area — tiles, elevation, buildings and overlays</div>
      </div>

      <Panel title="Build an Offline Package">
        <p className="panel__note">
          Pick one area, tick the layers you want, and the server bundles them into a single ATAK data
          package — imagery, DTED elevation, 3D buildings and image overlays for the same box, delivered in
          one sync. Each download below shows exactly what&apos;s inside. Draw an area on the operator map
          to prefill the box, or enter one below — no 3D-buildings package yet? Generate one inline, right
          where you pick it.
        </p>

        <OfflinePackageForm
          bbox={bbox}
          initialName={prefillName}
          onQueued={handleQueued}
          bboxFields={(
            <>
              <div className="field">
                <span className="field__label">Area (bounding box)</span>
                <span className="panel__note" style={{ marginTop: 2 }}>
                  {bboxFilled && (Number(bboxForm.minLat) >= Number(bboxForm.maxLat) || Number(bboxForm.minLon) >= Number(bboxForm.maxLon))
                    ? '⚠ South/West must be below North/East.'
                    : 'South-West and North-East corners, decimal degrees (WGS84).'}
                </span>
              </div>
              <Field label="South latitude" value={bboxForm.minLat} onChange={setBbox('minLat')} placeholder="50.85" />
              <Field label="West longitude" value={bboxForm.minLon} onChange={setBbox('minLon')} placeholder="-1.52" />
              <Field label="North latitude" value={bboxForm.maxLat} onChange={setBbox('maxLat')} placeholder="50.96" />
              <Field label="East longitude" value={bboxForm.maxLon} onChange={setBbox('maxLon')} placeholder="-1.30" />
            </>
          )}
        />

        <div className="form-actions" style={{ marginTop: 16, flexWrap: 'wrap' }}>
          <label className="field" style={{ maxWidth: 360 }}>
            <span className="field__label">Or import an existing .mbtiles</span>
            <input
              ref={upRef}
              className="field__input"
              type="file"
              accept=".mbtiles,application/octet-stream"
              onChange={upload}
              disabled={upBusy}
            />
          </label>
          {upBusy && <span className="form-feedback">Uploading…</span>}
          {feedback && (
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {feedback.msg}
            </span>
          )}
        </div>
      </Panel>

      <Panel title={`Downloads · ${jobs?.length ?? 0}`}>
        <DataTable columns={columns} rows={jobs} rowKey={(j) => j.id} empty="No offline packages yet." />
      </Panel>
    </>
  );
}
