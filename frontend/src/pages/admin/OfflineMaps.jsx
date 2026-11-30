// Offline Maps — the composer: draw/enter ONE area, then tick the layers to
// bundle (base map tiles + zoom range, DTED elevation, 3D-building package,
// image overlays). The server runs each layer over the shared bbox and bundles
// every produced artifact into ONE ATAK data package; each download shows a
// content label of exactly what's inside. Replaces the old three-door flow
// (tiles-only download + separate DTED page + an orphaned buildings panel).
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
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getOfflineMaps,
  estimateOfflinePackage,
  composeOfflinePackage,
  cancelOfflineMap,
  deleteOfflineMap,
  packageOfflineMap,
  attachOfflineMapToMission,
  downloadOfflineMap,
  uploadOfflineMap,
  getMissions,
  getMapPackages3d,
  getImageOverlays,
  getTeams,
} from '../../api.js';
import { dateTime } from '../../format.js';

const EMPTY_FORM = {
  name: '',
  minLat: '', minLon: '', maxLat: '', maxLon: '',
  tilesOn: true, source: 'osm', minZoom: '10', maxZoom: '14',
  dtedOn: false, dtedLevel: '1',
  buildingsOn: false, buildingsPkg: '',
  overlaysOn: false, overlayIds: [],
  delivery: 'none', mission: '',
};

const DTED_LEVELS = [
  { value: '0', label: 'DTED0 — ~1 km posts' },
  { value: '1', label: 'DTED1 — ~100 m posts' },
  { value: '2', label: 'DTED2 — ~30 m posts' },
];

const mb = (bytes) => (bytes > 0 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : bytes === 0 ? '0 B' : '—');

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

/** Multi-select team/group picker (checkbox list). Empty = public. */
function GroupPicker({ groups, selected, onToggle }) {
  if (groups.length === 0) return null;
  return (
    <div className="field">
      <span className="field__label">Groups (RBAC scope)</span>
      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 4 }}>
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

// One layer block: a toggle plus its controls (shown indented when enabled).
function Layer({ on, onToggle, label, hint, disabled, disabledNote, children }) {
  return (
    <div className="field" style={{ opacity: disabled ? 0.55 : 1 }}>
      <CheckField label={label} checked={on && !disabled} onChange={disabled ? () => {} : onToggle} />
      {hint && <span className="panel__note" style={{ marginTop: 2 }}>{disabled ? disabledNote || hint : hint}</span>}
      {on && !disabled && (
        <div style={{ paddingLeft: 24, paddingTop: 6, display: 'flex', flexDirection: 'column', gap: 8 }}>{children}</div>
      )}
    </div>
  );
}

export default function OfflineMaps() {
  const [sources, setSources] = useState([]);
  const [caps, setCaps] = useState({ maxTiles: 250000, maxDted: 24 });
  const [jobs, setJobs] = useState(null);
  const [missions, setMissions] = useState([]);
  const [buildingPkgs, setBuildingPkgs] = useState([]);
  const [overlays, setOverlays] = useState([]);
  const [groups, setGroups] = useState([]);
  const [selGroups, setSelGroups] = useState([]);
  const [form, setForm] = useState(EMPTY_FORM);
  const [estimate, setEstimate] = useState(null);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [upBusy, setUpBusy] = useState(false);
  const [attachFor, setAttachFor] = useState(null);
  const [attachSel, setAttachSel] = useState('');
  const confirm = useConfirm();
  const pollRef = useRef(null);
  const upRef = useRef(null);
  const prefilled = useRef(false);
  const location = useLocation();

  const load = async () => {
    const r = await getOfflineMaps();
    if (!r) return;
    setSources(r.sources);
    setCaps({ maxTiles: r.maxTiles, maxDted: r.maxDted });
    setJobs(r.jobs);
  };

  useEffect(() => {
    load();
    getMissions().then((m) => { if (Array.isArray(m)) setMissions(m); });
    getMapPackages3d().then((p) => { if (Array.isArray(p)) setBuildingPkgs(p); });
    getImageOverlays().then((o) => { if (Array.isArray(o)) setOverlays(o); });
    getTeams().then((t) => { if (Array.isArray(t)) setGroups(t); });
  }, []);

  // "Make ATAK map" (Map Studio) / the Elevation map tool deep-link here with a
  // bbox so the operator only ticks layers and builds.
  useEffect(() => {
    const p = location.state?.prefill;
    if (!p || prefilled.current) return;
    prefilled.current = true;
    setForm((f) => ({
      ...f,
      name: p.name ?? f.name,
      minLat: p.minLat != null ? String(p.minLat) : f.minLat,
      minLon: p.minLon != null ? String(p.minLon) : f.minLon,
      maxLat: p.maxLat != null ? String(p.maxLat) : f.maxLat,
      maxLon: p.maxLon != null ? String(p.maxLon) : f.maxLon,
    }));
    setFeedback({ ok: true, msg: `Area from Map Studio${p.name ? ` "${p.name}"` : ''} — tick the layers you want, then Build Package.` });
  }, [location.state]);

  // Poll while anything is queued/running so progress + content chips update.
  useEffect(() => {
    const active = (jobs ?? []).some((j) => j.status === 'queued' || j.status === 'running');
    clearInterval(pollRef.current);
    if (active) pollRef.current = setInterval(load, 3000);
    return () => clearInterval(pollRef.current);
  }, [jobs]);

  const set = (k) => (v) => { setForm((f) => ({ ...f, [k]: v })); setEstimate(null); };
  const toggle = (k) => () => { setForm((f) => ({ ...f, [k]: !f[k] })); setEstimate(null); };
  const toggleGroup = (name) =>
    setSelGroups((prev) => (prev.includes(name) ? prev.filter((n) => n !== name) : [...prev, name]));
  const toggleOverlay = (id) =>
    setForm((f) => ({ ...f, overlayIds: f.overlayIds.includes(id) ? f.overlayIds.filter((x) => x !== id) : [...f.overlayIds, id] }));

  const bboxFilled = [form.minLat, form.minLon, form.maxLat, form.maxLon]
    .every((v) => v !== '' && Number.isFinite(Number(v)));
  const anyLayer = form.tilesOn || form.dtedOn || (form.buildingsOn && form.buildingsPkg)
    || (form.overlaysOn && form.overlayIds.length > 0);

  const body = () => {
    const b = {
      name: form.name.trim(),
      minLat: Number(form.minLat), minLon: Number(form.minLon),
      maxLat: Number(form.maxLat), maxLon: Number(form.maxLon),
      delivery: form.delivery,
      groups: selGroups,
    };
    if (form.delivery === 'mission') b.mission = form.mission || undefined;
    if (form.tilesOn) b.tiles = { source: form.source, minZoom: Number(form.minZoom), maxZoom: Number(form.maxZoom) };
    if (form.dtedOn) b.dtedLevel = Number(form.dtedLevel);
    if (form.buildingsOn && form.buildingsPkg) b.buildingsPackage = form.buildingsPkg;
    if (form.overlaysOn && form.overlayIds.length) b.overlayIds = form.overlayIds;
    return b;
  };

  const runEstimate = async () => {
    setFeedback(null);
    const res = await estimateOfflinePackage({ ...body(), name: form.name.trim() || 'estimate' });
    if (res.ok) setEstimate(res.body);
    else setFeedback({ ok: false, msg: res.body?.error || 'Estimate failed.' });
  };

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await composeOfflinePackage(body());
    setBusy(false);
    if (res.ok) {
      const dest = form.delivery === 'mission' ? ` → mission ${form.mission} when done`
        : form.delivery === 'package' ? ' → data package when done' : '';
      setForm(EMPTY_FORM);
      setSelGroups([]);
      setEstimate(null);
      setFeedback({ ok: true, msg: `Queued "${res.body.name}"${dest}.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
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

  const source = sources.find((s) => s.id === form.source);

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
          (Map Studio / Elevation tools) to prefill the box.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Name" value={form.name} onChange={set('name')} placeholder="AO Southampton" required />

          <div className="field">
            <span className="field__label">Area (bounding box)</span>
            <span className="panel__note" style={{ marginTop: 2 }}>
              {bboxFilled && (Number(form.minLat) >= Number(form.maxLat) || Number(form.minLon) >= Number(form.maxLon))
                ? '⚠ South/West must be below North/East.'
                : 'South-West and North-East corners, decimal degrees (WGS84).'}
            </span>
          </div>
          <Field label="South latitude" value={form.minLat} onChange={set('minLat')} placeholder="50.85" />
          <Field label="West longitude" value={form.minLon} onChange={set('minLon')} placeholder="-1.52" />
          <Field label="North latitude" value={form.maxLat} onChange={set('maxLat')} placeholder="50.96" />
          <Field label="East longitude" value={form.maxLon} onChange={set('maxLon')} placeholder="-1.30" />

          <div className="field">
            <span className="field__label">Layers to include</span>
          </div>

          <Layer on={form.tilesOn} onToggle={toggle('tilesOn')} label="Base map tiles" hint="Raster imagery (MBTiles) for the area.">
            <SelectField
              label="Map source"
              value={form.source}
              onChange={set('source')}
              options={sources.map((s) => ({ value: s.id, label: `${s.label} (max z${s.maxZoom})` }))}
            />
            <Field label="Min zoom" value={form.minZoom} onChange={set('minZoom')} placeholder="10" />
            <Field label="Max zoom" value={form.maxZoom} onChange={set('maxZoom')} placeholder="14" />
          </Layer>

          <Layer on={form.dtedOn} onToggle={toggle('dtedOn')} label="DTED elevation" hint="Copernicus GLO-30 → DTED, for terrain/LOS in ATAK.">
            <SelectField label="DTED level" value={form.dtedLevel} onChange={set('dtedLevel')} options={DTED_LEVELS} />
          </Layer>

          <Layer
            on={form.buildingsOn}
            onToggle={toggle('buildingsOn')}
            label="3D buildings"
            hint="Bundle a Map Studio 3D-buildings package as a ground overlay — extruded building footprints that layer on top of the base map in ATAK, not a standalone map of their own."
            disabled={buildingPkgs.length === 0}
            disabledNote="No 3D-buildings packages yet — build one in Map Studio (Output: “3D buildings package”) first."
          >
            <SelectField
              label="Buildings package"
              value={form.buildingsPkg}
              onChange={set('buildingsPkg')}
              options={[{ value: '', label: '— select a package —' },
                ...buildingPkgs.map((p) => ({ value: p.name, label: `${p.name} (${mb(p.sizeBytes)})` }))]}
            />
          </Layer>

          <Layer
            on={form.overlaysOn}
            onToggle={toggle('overlaysOn')}
            label="Image overlays"
            hint="Imported KMZ GroundOverlays (GRGs) bundled as KMZ in the package."
            disabled={overlays.length === 0}
            disabledNote="No image overlays imported yet."
          >
            <div style={{ display: 'flex', flexDirection: 'column', gap: 5 }}>
              {overlays.map((o) => (
                <label key={o.id} style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer' }}>
                  <input type="checkbox" checked={form.overlayIds.includes(o.id)} onChange={() => { toggleOverlay(o.id); setEstimate(null); }} />
                  {o.name}
                </label>
              ))}
            </div>
          </Layer>

          <SelectField
            label="When finished (ATAK delivery)"
            value={form.delivery}
            onChange={set('delivery')}
            options={[
              { value: 'none', label: '— build only (shows on Data Packages) —' },
              { value: 'package', label: 'Publish as a data package' },
              { value: 'mission', label: 'Add to a mission' },
            ]}
          />
          {form.delivery === 'mission' && (
            <SelectField
              label="Mission"
              value={form.mission}
              onChange={set('mission')}
              options={[{ value: '', label: '— select a mission —' },
                ...missions.map((m) => ({ value: m.name, label: m.name }))]}
            />
          )}

          <GroupPicker groups={groups} selected={selGroups} onToggle={toggleGroup} />

          <div className="form-actions">
            <button type="button" className="btn btn--ghost" onClick={runEstimate} disabled={!bboxFilled || !anyLayer}>
              Estimate
            </button>
            <button className="btn" type="submit" disabled={busy || !form.name.trim() || !bboxFilled || !anyLayer}>
              {busy ? 'Queuing…' : 'Build Package'}
            </button>
            {estimate && (
              <span className={`form-feedback ${estimate.tiles > estimate.maxTiles || estimate.dtedTiles > estimate.maxDted ? 'form-feedback--error' : 'form-feedback--ok'}`}>
                {form.tilesOn && `≈ ${estimate.tiles.toLocaleString()} tiles, ~${Math.max(1, Math.round(estimate.approxMb))} MB`}
                {form.tilesOn && estimate.dtedTiles > 0 && ' · '}
                {estimate.dtedTiles > 0 && `${estimate.dtedTiles} DTED tile${estimate.dtedTiles === 1 ? '' : 's'}`}
                {estimate.tiles > estimate.maxTiles ? ' — over the tile cap, shrink the area or zoom' : ''}
                {estimate.dtedTiles > estimate.maxDted ? ` — over the ${estimate.maxDted}-DTED-tile cap, shrink the area` : ''}
              </span>
            )}
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>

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
        </div>
      </Panel>

      <Panel title={`Downloads · ${jobs?.length ?? 0}`}>
        <DataTable columns={columns} rows={jobs} rowKey={(j) => j.id} empty="No offline packages yet." />
      </Panel>
    </>
  );
}
