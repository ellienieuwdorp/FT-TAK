// Elevation: build DTED elevation data packages from the public Copernicus
// GLO-30 DEM. Pick a bounding box + DTED level; the server downloads the
// covering 1°×1° GeoTIFF tiles, converts them with GDAL, lays them out
// ATAK-style (dted/e004/n52.dt2) in a mission package zip, and registers it
// as a normal RBAC-scoped data package — it appears on Data Packages and
// syncs to devices like any other package.
//   GET    /api/elevation/jobs
//   POST   /api/elevation/package
//   POST   /api/elevation/jobs/{id}/cancel
//   DELETE /api/elevation/jobs/{id}

import { useEffect, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getElevationJobs,
  createElevationPackage,
  cancelElevationJob,
  deleteElevationJob,
  deleteElevationJobPackage,
  publishElevationJobPackage,
  clearElevationCache,
  getTeams,
} from '../../api.js';
import { dateTime } from '../../format.js';

const EMPTY_FORM = { name: '', level: '0', south: '', west: '', north: '', east: '' };

// Observed per-tile package sizes (mid-latitudes; polar tiles are narrower).
const LEVELS = [
  { value: '0', label: 'DTED0 — ~1 km posts, ≈20 KB/tile' },
  { value: '1', label: 'DTED1 — ~100 m posts, ≈1.5 MB/tile' },
  { value: '2', label: 'DTED2 — ~30 m posts, ≈25 MB/tile' },
];
const MB_PER_TILE = { 0: 0.02, 1: 1.5, 2: 25 };

const mb = (bytes) => (bytes > 0 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : '—');

/** 1°×1° tiles covering the bbox — mirrors ElevationService.Cells. */
function tileCount({ south, west, north, east }) {
  const s = Number(south); const w = Number(west); const n = Number(north); const e = Number(east);
  if (![s, w, n, e].every(Number.isFinite) || s >= n || w >= e) return null;
  const rows = Math.max(1, Math.ceil(n) - Math.floor(s));
  const cols = Math.max(1, Math.ceil(e) - Math.floor(w));
  return rows * cols;
}

/** Multi-select team/group picker (checkbox list). Empty selection = public. */
function GroupPicker({ groups, selected, onToggle }) {
  return (
    <div className="field">
      <span className="field__label">Groups (RBAC scope)</span>
      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 4 }}>
        {groups.length === 0 && <span className="panel__note">No teams defined — package will be public.</span>}
        {groups.map((g) => (
          <label key={g.name} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, cursor: 'pointer' }}>
            <input type="checkbox" checked={selected.includes(g.name)} onChange={() => onToggle(g.name)} />
            {g.name}
          </label>
        ))}
      </div>
      <span className="panel__note" style={{ paddingTop: 4 }}>
        {selected.length === 0 ? 'Public — visible to every device.' : `Visible to: ${selected.join(', ')}`}
      </span>
    </div>
  );
}

export default function Elevation() {
  const [jobs, setJobs] = useState(null);
  const [maxTiles, setMaxTiles] = useState(24);
  const [cacheBytes, setCacheBytes] = useState(0);
  const [groups, setGroups] = useState([]);
  const [selGroups, setSelGroups] = useState([]);
  const [form, setForm] = useState(EMPTY_FORM);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const pollRef = useRef(null);
  const confirm = useConfirm();

  const load = async () => {
    const r = await getElevationJobs();
    if (!r) return;
    setMaxTiles(r.maxTiles);
    setCacheBytes(r.cacheBytes ?? 0);
    setJobs(r.jobs);
  };

  useEffect(() => {
    load();
    getTeams().then((t) => {
      if (Array.isArray(t)) setGroups(t);
    });
  }, []);

  // Poll while anything is queued/running so progress moves.
  useEffect(() => {
    const active = (jobs ?? []).some((j) => j.status === 'queued' || j.status === 'running');
    clearInterval(pollRef.current);
    if (active) pollRef.current = setInterval(load, 3000);
    return () => clearInterval(pollRef.current);
  }, [jobs]);

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v }));
  const toggleGroup = (name) =>
    setSelGroups((prev) => (prev.includes(name) ? prev.filter((n) => n !== name) : [...prev, name]));

  const tiles = tileCount(form);
  const level = Number(form.level);
  const approxMb = tiles ? tiles * MB_PER_TILE[level] : null;
  const bboxFilled = [form.south, form.west, form.north, form.east]
    .every((v) => v !== '' && Number.isFinite(Number(v)));

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await createElevationPackage({
      name: form.name.trim(),
      level,
      south: Number(form.south),
      west: Number(form.west),
      north: Number(form.north),
      east: Number(form.east),
      groups: selGroups,
    });
    setBusy(false);
    if (res.ok) {
      setForm(EMPTY_FORM);
      setSelGroups([]);
      setFeedback({ ok: true, msg: `Queued ${res.body.name} — ${res.body.tilesTotal} tile(s) at DTED${res.body.level}.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const cancel = async (j) => {
    await cancelElevationJob(j.id);
    load();
  };

  const remove = async (j) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Remove elevation job ${j.name}? A published data package stays — delete it with "Delete package".`))) return;
    await deleteElevationJob(j.id);
    load();
  };

  const removePackage = async (j) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete the data package produced by ${j.name}? Devices stop receiving it.`))) return;
    const res = await deleteElevationJobPackage(j.id);
    setFeedback(res.ok
      ? { ok: true, msg: 'Package deleted.' }
      : { ok: false, msg: res.body?.error || 'Package delete failed.' });
    load();
  };

  // Build produces the DTED data; publish it as a data package on demand.
  const publishPkg = async (j) => {
    setFeedback({ ok: true, msg: `Publishing "${j.name}"…` });
    const res = await publishElevationJobPackage(j.id);
    setFeedback(res.ok
      ? { ok: true, msg: `Published "${j.name}" — now on Data Packages.` }
      : { ok: false, msg: res.body?.error || 'Publish failed.' });
    load();
  };

  const clearCache = async () => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Clear ${mb(cacheBytes)} of cached DEM/DTED tiles? Future packages re-download what they need.`))) return;
    const res = await clearElevationCache();
    setFeedback(res.ok
      ? { ok: true, msg: `Cache cleared — ${mb(res.body?.freedBytes ?? 0)} freed.` }
      : { ok: false, msg: res.body?.error || 'Cache clear failed.' });
    load();
  };

  const columns = [
    { key: 'name', header: 'Name', render: (j) => j.name },
    { key: 'level', header: 'Level', render: (j) => `DTED${j.level}` },
    {
      key: 'area',
      header: 'Area',
      render: (j) => (
        <span className="data-table__mono">
          {j.south.toFixed(2)},{j.west.toFixed(2)} → {j.north.toFixed(2)},{j.east.toFixed(2)}
        </span>
      ),
    },
    {
      key: 'progress',
      header: 'Progress',
      render: (j) => {
        const label = `${j.tilesDone}/${j.tilesTotal} tiles${j.tilesMissing ? ` (${j.tilesMissing} ocean)` : ''}`;
        return j.status === 'running' && j.stage ? `${label} — ${j.stage}` : label;
      },
    },
    { key: 'groups', header: 'Groups', render: (j) => (j.groups?.length ? j.groups.join(', ') : 'public') },
    { key: 'size', header: 'Package', render: (j) => mb(j.sizeBytes) },
    {
      key: 'status',
      header: 'Status',
      render: (j) => (
        <span className={`chip ${j.status === 'done' ? 'chip--brand' : 'chip--off'}`} title={j.error || undefined}>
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
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => cancel(j)}>
              Cancel
            </button>
          )}
          {j.status === 'done' && !j.packageId && (
            <button type="button" className="btn btn--sm" onClick={() => publishPkg(j)}>
              Add to data package
            </button>
          )}
          {j.status === 'done' && j.packageId && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => removePackage(j)}>
              Delete package
            </button>
          )}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(j)}>
            Remove
          </button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Elevation</h1>
        <div className="page-head__sub">Build DTED elevation data packages from Copernicus GLO-30</div>
      </div>

      <Panel title="Build an Elevation Package">
        <p className="panel__note">
          The covering 1°×1° DEM tiles are downloaded from the public Copernicus GLO-30 bucket,
          converted to DTED with GDAL and zipped ATAK-style
          (<span className="data-table__mono">dted/e004/n52.dt2</span>). The result is a normal data
          package on the Data Packages page — devices import it straight into their DTED store.
          Tiles over open ocean don&apos;t exist upstream and are skipped. Downloads and conversions
          are cached, so overlapping areas re-package quickly.
        </p>
        <p className="panel__note">
          Built elevation also feeds the <strong>web map&apos;s 3D terrain</strong>: where AWS
          terrain tiles aren&apos;t reachable (offline, or a gap), the map draws relief from this
          DTED instead — so 3D keeps working wherever you&apos;ve built coverage.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Name" value={form.name} onChange={set('name')} placeholder="AO Netherlands DTED" required />
          <SelectField label="DTED level" value={form.level} onChange={set('level')} options={LEVELS} />
          <Field label="South latitude" value={form.south} onChange={set('south')} placeholder="52.0" />
          <Field label="West longitude" value={form.west} onChange={set('west')} placeholder="4.0" />
          <Field label="North latitude" value={form.north} onChange={set('north')} placeholder="52.9" />
          <Field label="East longitude" value={form.east} onChange={set('east')} placeholder="4.9" />
          <GroupPicker groups={groups} selected={selGroups} onToggle={toggleGroup} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.name.trim() || !bboxFilled}>
              {busy ? 'Queuing…' : 'Build Package'}
            </button>
            {tiles != null && (
              <span className={`form-feedback ${tiles > maxTiles ? 'form-feedback--error' : 'form-feedback--ok'}`}>
                {tiles} tile{tiles === 1 ? '' : 's'}, ≈{approxMb < 1 ? approxMb.toFixed(2) : Math.round(approxMb)} MB
                {tiles > maxTiles ? ` — over the ${maxTiles}-tile cap, shrink the area` : ''}
              </span>
            )}
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title={`Jobs · ${jobs?.length ?? 0}`}>
        {cacheBytes > 0 && (
          <div className="form-actions" style={{ marginBottom: 10 }}>
            <span className="panel__note" style={{ margin: 0 }}>
              Cached DEM/DTED tiles: {mb(cacheBytes)} (reused by overlapping areas).
            </span>
            <button type="button" className="btn btn--ghost btn--sm" onClick={clearCache}>
              Clear cache
            </button>
          </div>
        )}
        <DataTable columns={columns} rows={jobs} rowKey={(j) => j.id} empty="No elevation packages yet." />
      </Panel>
    </>
  );
}
