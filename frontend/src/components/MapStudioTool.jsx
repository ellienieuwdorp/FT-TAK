// Operator-map Map Studio tool — a map-rail button that opens a LEFT sidebar
// (generate a vector map) and a RIGHT sidebar (builds + packages). FT-TAK's
// built-in tile studio, right on the map: pick a Geofabrik region or grab the
// current map view as a bounds box, build vector tiles (with building heights)
// via the Planetiler sidecar, and manage the output packages.

import { useEffect, useState } from 'react';
import {
  getMapStudioSources, getMapBuilds, createMapBuild, cancelMapBuild,
  getMapPackages, deleteMapPackage,
} from '../api.js';

const REGION_PRESETS = ['monaco', 'netherlands', 'belgium', 'great-britain', 'france', 'germany', 'switzerland', 'us/california'];
const fmtBytes = (n) => {
  const v = Number(n) || 0;
  if (v < 1048576) return `${(v / 1024).toFixed(0)} KB`;
  if (v < 1073741824) return `${(v / 1048576).toFixed(1)} MB`;
  return `${(v / 1073741824).toFixed(2)} GB`;
};
const STATE_CHIP = { queued: 'chip--warn', running: 'chip--warn', done: 'chip--ok', failed: 'chip--off', unknown: 'chip--off' };

export default function MapStudioTool({ map }) {
  const [open, setOpen] = useState(false);
  const [sources, setSources] = useState([]);
  const [jobs, setJobs] = useState([]);
  const [packages, setPackages] = useState([]);
  const [form, setForm] = useState({ name: '', mode: 'region', area: 'monaco', bounds: '', minZoom: 0, maxZoom: 14 });
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);

  const load = async () => {
    const [s, j, p] = await Promise.all([getMapStudioSources(), getMapBuilds(), getMapPackages()]);
    if (Array.isArray(s)) setSources(s);
    if (Array.isArray(j)) setJobs(j);
    if (Array.isArray(p)) setPackages(p);
  };

  useEffect(() => {
    if (!open) return undefined;
    load();
    const t = setInterval(load, 4000);
    return () => clearInterval(t);
  }, [open]);

  const set = (k, v) => setForm((f) => ({ ...f, [k]: v }));

  const useMapView = () => {
    try {
      const b = map?.getBounds?.();
      if (!b) return;
      const r = (n) => Number(n).toFixed(4);
      set('bounds', `${r(b.getWest())},${r(b.getSouth())},${r(b.getEast())},${r(b.getNorth())}`);
      set('mode', 'bounds');
    } catch { /* map not ready */ }
  };

  const build = async () => {
    setFeedback(null);
    if (!form.name.trim()) { setFeedback({ ok: false, msg: 'Name the map.' }); return; }
    const body = { name: form.name.trim(), minZoom: Number(form.minZoom) || 0, maxZoom: Number(form.maxZoom) || 14 };
    if (form.mode === 'region') {
      if (!form.area.trim()) { setFeedback({ ok: false, msg: 'Pick a region.' }); return; }
      body.area = form.area.trim();
    } else {
      if (!/^-?\d+(\.\d+)?(,-?\d+(\.\d+)?){3}$/.test(form.bounds.trim())) {
        setFeedback({ ok: false, msg: 'Bounds: minLon,minLat,maxLon,maxLat (or "use map view").' }); return;
      }
      body.bounds = form.bounds.trim();
    }
    setBusy(true);
    const res = await createMapBuild(body);
    setBusy(false);
    if (res.ok) { setFeedback({ ok: true, msg: `"${res.body?.name}" queued.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
  };

  return (
    <>
      <button
        type="button"
        className={`map-rail__tool ${open ? 'map-rail__tool--active' : ''}`}
        onClick={() => setOpen((o) => !o)}
        title="Map Studio — generate &amp; package vector maps"
        aria-label="Map Studio"
      >
        🗺
      </button>

      {open && (
        <>
          {/* LEFT sidebar: generate */}
          <div className="studio-tool studio-tool--left">
            <div className="studio-tool__head">
              <strong>Map Studio</strong>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setOpen(false)} aria-label="Close">✕</button>
            </div>
            <div className="studio-tool__body">
              <label className="field"><span className="field__label">Map name</span>
                <input className="field__input" value={form.name} onChange={(e) => set('name', e.target.value)} placeholder="ao-north" />
              </label>
              <div className="studio-tool__seg">
                <button type="button" className={`btn btn--sm ${form.mode === 'region' ? '' : 'btn--ghost'}`} onClick={() => set('mode', 'region')}>Region</button>
                <button type="button" className={`btn btn--sm ${form.mode === 'bounds' ? '' : 'btn--ghost'}`} onClick={() => set('mode', 'bounds')}>Bounds</button>
              </div>
              {form.mode === 'region' ? (
                <label className="field"><span className="field__label">Geofabrik region</span>
                  <input className="field__input" list="studio-regions" value={form.area} onChange={(e) => set('area', e.target.value)} placeholder="netherlands" />
                  <datalist id="studio-regions">{REGION_PRESETS.map((r) => <option key={r} value={r} />)}</datalist>
                </label>
              ) : (
                <label className="field"><span className="field__label">Bounds (minLon,minLat,maxLon,maxLat)</span>
                  <input className="field__input" value={form.bounds} onChange={(e) => set('bounds', e.target.value)} placeholder="4.7,52.3,5.0,52.45" />
                  <button type="button" className="btn btn--ghost btn--sm" style={{ marginTop: 6 }} onClick={useMapView}>⬓ Use current map view</button>
                </label>
              )}
              <div className="studio-tool__grid2">
                <label className="field"><span className="field__label">Min zoom</span>
                  <input className="field__input" type="number" value={form.minZoom} onChange={(e) => set('minZoom', e.target.value)} /></label>
                <label className="field"><span className="field__label">Max zoom</span>
                  <input className="field__input" type="number" value={form.maxZoom} onChange={(e) => set('maxZoom', e.target.value)} /></label>
              </div>
              <div className="form-actions">
                <button className="btn" type="button" disabled={busy} onClick={build}>{busy ? 'Queuing…' : 'Build map'}</button>
                {feedback && <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>}
              </div>
              <p className="studio-tool__note">Vector tiles with building heights (Planetiler). Enable <b>3D Buildings</b> in Layers once a package is ready.</p>
            </div>
          </div>

          {/* RIGHT sidebar: builds + packages */}
          <div className="studio-tool studio-tool--right">
            <div className="studio-tool__head"><strong>Builds &amp; Packages</strong></div>
            <div className="studio-tool__body">
              <div className="studio-tool__label">Builds · {jobs.length}</div>
              {jobs.length === 0 && <div className="studio-tool__note">No builds yet.</div>}
              {jobs.map((j) => (
                <div key={j.id} className="studio-tool__row">
                  <span className={`chip ${STATE_CHIP[j.state] || 'chip--off'}`}><span className="chip__dot" />{j.state.toUpperCase()}</span>
                  <span className="data-table__mono">{j.name}</span>
                  <span className="studio-tool__dim">{j.detail || j.area || j.bounds || ''}</span>
                  <span style={{ flex: 1 }} />
                  <button type="button" className="btn btn--ghost btn--sm" onClick={() => { cancelMapBuild(j.id).then(load); }}>✕</button>
                </div>
              ))}
              <div className="studio-tool__label" style={{ marginTop: 12 }}>Packages · {packages.length}</div>
              {packages.length === 0 && <div className="studio-tool__note">No vector packages yet.</div>}
              {packages.map((p) => (
                <div key={p.name} className="studio-tool__row">
                  <span className="data-table__mono">{p.name}</span>
                  <span className="studio-tool__dim">{fmtBytes(p.sizeBytes)}</span>
                  <span style={{ flex: 1 }} />
                  <button type="button" className="btn btn--ghost btn--sm" onClick={() => {
                    // eslint-disable-next-line no-alert
                    if (window.confirm(`Delete package "${p.name}"?`)) deleteMapPackage(p.name).then(load);
                  }}>Delete</button>
                </div>
              ))}
              <div className="studio-tool__label" style={{ marginTop: 12 }}>Tile sources · {sources.length}</div>
              {sources.map((s) => (
                <div key={s.id} className="studio-tool__row">
                  <span className="data-table__mono">{s.id}</span>
                  <span className="studio-tool__dim">{s.label}</span>
                </div>
              ))}
            </div>
          </div>
        </>
      )}
    </>
  );
}
