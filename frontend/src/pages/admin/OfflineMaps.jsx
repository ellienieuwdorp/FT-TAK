// Offline Maps: bulk-download a map area (bounding box + zoom range) to the
// server so the deployment can run disconnected. The result is a standard
// MBTiles file — download it for ATAK/iTAK (atak/layers or Import Manager),
// or publish it as a data package (imagery/*.mbtiles, the same shape ATAK
// exports) so devices pull it over the normal package sync. The downloaded
// tiles also prime the server's web tile cache, so the web map keeps working
// without internet.
//   GET    /api/offlinemaps
//   POST   /api/offlinemaps/estimate | /api/offlinemaps
//   POST   /api/offlinemaps/{id}/cancel | /{id}/package | /{id}/mission
//   GET    /api/offlinemaps/{id}/file
//   DELETE /api/offlinemaps/{id}
// The create form and per-row actions can also publish a data package and/or
// attach it to a mission on the fly; "Make ATAK map" in Map Studio deep-links
// here with a build's bounds prefilled.

import { useEffect, useRef, useState } from 'react';
import { useLocation } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField } from '../../components/Field.jsx';
import {
  getOfflineMaps,
  estimateOfflineMap,
  createOfflineMap,
  cancelOfflineMap,
  deleteOfflineMap,
  packageOfflineMap,
  attachOfflineMapToMission,
  downloadOfflineMap,
  uploadOfflineMap,
  getMissions,
  getMapPackages,
} from '../../api.js';
import { dateTime } from '../../format.js';

const EMPTY_FORM = {
  name: '', source: 'osm', minZoom: '10', maxZoom: '14',
  minLat: '', minLon: '', maxLat: '', maxLon: '',
  publishPackage: false, mission: '',
};

const mb = (bytes) => (bytes > 0 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : '—');

export default function OfflineMaps() {
  const [sources, setSources] = useState([]);
  const [jobs, setJobs] = useState(null);
  const [missions, setMissions] = useState([]);
  const [buildingPkgs, setBuildingPkgs] = useState([]); // Map Studio vector packages (3D buildings)
  const [form, setForm] = useState(EMPTY_FORM);
  const [estimate, setEstimate] = useState(null);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [upBusy, setUpBusy] = useState(false);
  const [attachFor, setAttachFor] = useState(null); // job id whose mission picker is open
  const [attachSel, setAttachSel] = useState('');
  const pollRef = useRef(null);
  const upRef = useRef(null);
  const prefilled = useRef(false);
  const location = useLocation();

  const load = async () => {
    const r = await getOfflineMaps();
    if (!r) return;
    setSources(r.sources);
    setJobs(r.jobs);
  };

  useEffect(() => {
    load();
    getMissions().then((m) => { if (Array.isArray(m)) setMissions(m); });
    getMapPackages().then((p) => { if (Array.isArray(p)) setBuildingPkgs(p); });
  }, []);

  // Stream a Map Studio vector package into ATAK as 3D buildings (render_height
  // extrusion) — the companion to a raster offline map. Copies the tak:// import
  // deep link for the ATAK vector-streaming descriptor.
  const atakBuildings = async (name) => {
    const descriptor = `${window.location.origin}/api/mapstudio/atak/${encodeURIComponent(name)}/descriptor.json`;
    const link = `tak://com.atakmap.app/import?url=${encodeURIComponent(descriptor)}`;
    try {
      await navigator.clipboard.writeText(link);
      setFeedback({ ok: true, msg: `3D buildings "${name}" — ATAK import link copied. Import it alongside this map's imagery (or ATAK → Import Manager → URL → ${descriptor}).` });
    } catch {
      setFeedback({ ok: true, msg: link });
    }
  };

  // "Make ATAK map" in Map Studio navigates here with the build's bbox so the
  // operator only has to pick a raster source + zoom, then Download Area.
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
    setFeedback({ ok: true, msg: `Area from Map Studio${p.name ? ` "${p.name}"` : ''} — pick a map source and zoom, then Download Area.` });
  }, [location.state]);

  // Poll while anything is queued/running so progress bars move.
  useEffect(() => {
    const active = (jobs ?? []).some((j) => j.status === 'queued' || j.status === 'running');
    clearInterval(pollRef.current);
    if (active) pollRef.current = setInterval(load, 3000);
    return () => clearInterval(pollRef.current);
  }, [jobs]);

  const set = (k) => (v) => {
    setForm((f) => ({ ...f, [k]: v }));
    setEstimate(null);
  };

  const body = () => ({
    name: form.name.trim(),
    source: form.source,
    minZoom: Number(form.minZoom),
    maxZoom: Number(form.maxZoom),
    minLat: Number(form.minLat),
    minLon: Number(form.minLon),
    maxLat: Number(form.maxLat),
    maxLon: Number(form.maxLon),
    publishPackage: !!form.publishPackage,
    mission: form.mission || undefined,
  });

  const bboxFilled = [form.minLat, form.minLon, form.maxLat, form.maxLon]
    .every((v) => v !== '' && Number.isFinite(Number(v)));

  const runEstimate = async () => {
    setFeedback(null);
    const res = await estimateOfflineMap({ ...body(), name: form.name.trim() || 'estimate' });
    if (res.ok) setEstimate(res.body);
    else setFeedback({ ok: false, msg: res.body?.error || 'Estimate failed.' });
  };

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await createOfflineMap(body());
    setBusy(false);
    if (res.ok) {
      const dest = form.mission ? ` → mission ${form.mission} when done`
        : form.publishPackage ? ' → data package when done' : '';
      setForm(EMPTY_FORM);
      setEstimate(null);
      setFeedback({ ok: true, msg: `Queued ${res.body.name} (${res.body.tilesTotal.toLocaleString()} tiles)${dest}.` });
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

  // Publish (if needed) + attach to a mission — devices subscribed to it pull
  // the map over sync. Mirrors the admin "attach package to mission" flow.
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
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Delete offline map ${j.name}? The MBTiles file is removed (published data packages stay).`)) return;
    await deleteOfflineMap(j.id);
    load();
  };

  const columns = [
    { key: 'name', header: 'Name', render: (j) => j.name },
    { key: 'source', header: 'Source', render: (j) => j.sourceLabel || j.source },
    { key: 'zoom', header: 'Zoom', render: (j) => `${j.minZoom}–${j.maxZoom}` },
    {
      key: 'progress',
      header: 'Progress',
      render: (j) => {
        const pct = j.tilesTotal > 0 ? Math.min(100, Math.round((j.tilesDone / j.tilesTotal) * 100)) : 0;
        return j.status === 'running' || j.status === 'queued'
          ? `${pct}% (${j.tilesDone.toLocaleString()}/${j.tilesTotal.toLocaleString()})`
          : `${j.tilesDone.toLocaleString()} tiles${j.tilesFailed ? ` (${j.tilesFailed} failed)` : ''}`;
      },
    },
    { key: 'size', header: 'Size', render: (j) => mb(j.sizeBytes) },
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
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => cancelOfflineMap(j.id).then(load)}>
              Cancel
            </button>
          )}
          {j.status === 'done' && (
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
        <div className="page-head__sub">Download map areas for disconnected operation</div>
      </div>

      <Panel title="Download an Area">
        <p className="panel__note">
          Tiles are pulled once into a standard <span className="data-table__mono">.mbtiles</span> file —
          import it on ATAK/iTAK directly, or publish it as a data package so devices fetch it from this
          server. The same tiles feed the web map&apos;s cache, so this console keeps its basemap without
          internet. Mind the provider&apos;s terms: keep areas and zoom levels modest.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Name" value={form.name} onChange={set('name')} placeholder="AO Southampton" required />
          <SelectField
            label="Map source"
            value={form.source}
            onChange={set('source')}
            options={sources.map((s) => ({ value: s.id, label: `${s.label} (max z${s.maxZoom})` }))}
          />
          <Field label="Min zoom" value={form.minZoom} onChange={set('minZoom')} placeholder="10" />
          <Field label="Max zoom" value={form.maxZoom} onChange={set('maxZoom')} placeholder="14" />
          <Field label="South latitude" value={form.minLat} onChange={set('minLat')} placeholder="50.85" />
          <Field label="West longitude" value={form.minLon} onChange={set('minLon')} placeholder="-1.52" />
          <Field label="North latitude" value={form.maxLat} onChange={set('maxLat')} placeholder="50.96" />
          <Field label="East longitude" value={form.maxLon} onChange={set('maxLon')} placeholder="-1.30" />
          <div className="field">
            <span className="field__label">When finished (ATAK delivery)</span>
            <label style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer', paddingTop: 4 }}>
              <input
                type="checkbox"
                checked={form.publishPackage}
                onChange={(e) => set('publishPackage')(e.target.checked)}
              />
              Publish as a data package when the download completes
            </label>
          </div>
          <SelectField
            label="Add to mission (optional)"
            value={form.mission}
            onChange={set('mission')}
            options={[{ value: '', label: '— none (download only) —' },
              ...missions.map((m) => ({ value: m.name, label: m.name }))]}
          />
          {form.mission && (
            <p className="panel__note" style={{ marginTop: -4 }}>
              A data package is published and attached to <b>{form.mission}</b> automatically — subscribed
              devices pull it over sync.
            </p>
          )}
          <div className="form-actions">
            <button
              type="button"
              className="btn btn--ghost"
              onClick={runEstimate}
              disabled={!bboxFilled}
            >
              Estimate
            </button>
            <button className="btn" type="submit" disabled={busy || !form.name.trim() || !bboxFilled}>
              {busy ? 'Queuing…' : 'Download Area'}
            </button>
            {estimate && (
              <span className="form-feedback form-feedback--ok">
                ≈ {estimate.tiles.toLocaleString()} tiles, ~{Math.max(1, Math.round(estimate.approxMb))} MB
                {estimate.tiles > estimate.maxTiles ? ' — over the cap, shrink the area or zoom' : ''}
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
        <DataTable columns={columns} rows={jobs} rowKey={(j) => j.id} empty="No offline maps yet." />
      </Panel>

      <Panel title="3D Buildings for ATAK">
        <p className="panel__note">
          Add <b>3D buildings</b> alongside an offline map: pick a Map Studio vector package and import it
          into ATAK as a vector-streaming source — ATAK extrudes the building footprints in 3D
          (<span className="data-table__mono">render_height</span>) and drapes your imagery underneath.
          Build a package in <b>Map Studio</b> for the area first.
        </p>
        {buildingPkgs.length === 0 ? (
          <span className="panel__note" style={{ margin: 0 }}>No Map Studio vector packages yet — build one in Map Studio.</span>
        ) : (
          <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
            {buildingPkgs.map((p) => (
              <div key={p.name} style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
                <span className="data-table__mono">{p.name}</span>
                <span style={{ flex: 1 }} />
                <button type="button" className="btn btn--ghost btn--sm" onClick={() => atakBuildings(p.name)}
                  title="Copy the ATAK import link to stream these buildings into ATAK as 3D vector">
                  Copy ATAK buildings link
                </button>
              </div>
            ))}
          </div>
        )}
      </Panel>
    </>
  );
}
