import { useEffect, useRef, useState } from 'react';
import {
  getElevationJobs, createElevationPackage, cancelElevationJob, getTeams, getMe,
} from '../api.js';

// Operator map tool for DTED elevation packages: one rail button (admin only —
// the backend endpoint is admin-gated) arms a box draw. Press a corner and DRAG
// to the opposite corner (map panning is suspended while armed), release, then a
// small panel asks for DTED level / package name / RBAC groups and submits to
// the same POST /api/elevation/package the Admin → Elevation page uses. Job
// progress polls GET /api/elevation/jobs; a finished job points at the Data
// Packages page where the package landed.
//
// Self-contained like MapDrawTools/FocusAreaTool: owns its rail button, map
// interactions, preview source and panels.

const PREVIEW_SRC = 'fttak-elevation-preview';
const AMBER = '#f59e0b';

const LEVELS = [
  { value: '0', label: 'DTED0 — ~1 km posts, ≈20 KB/tile' },
  { value: '1', label: 'DTED1 — ~100 m posts, ≈1.5 MB/tile' },
  { value: '2', label: 'DTED2 — ~30 m posts, ≈25 MB/tile' },
];
const MB_PER_TILE = { 0: 0.02, 1: 1.5, 2: 25 };

/** 1°×1° tiles covering the bbox — mirrors ElevationService.Cells. */
function tileCount(b) {
  if (!b || b.south >= b.north || b.west >= b.east) return null;
  return Math.max(1, Math.ceil(b.north) - Math.floor(b.south))
    * Math.max(1, Math.ceil(b.east) - Math.floor(b.west));
}

function boxFc(b) {
  if (!b) return { type: 'FeatureCollection', features: [] };
  const ring = [
    [b.west, b.south], [b.east, b.south], [b.east, b.north], [b.west, b.north], [b.west, b.south],
  ];
  return {
    type: 'FeatureCollection',
    features: [{ type: 'Feature', geometry: { type: 'Polygon', coordinates: [ring] }, properties: {} }],
  };
}

function toBox(a, b) {
  return {
    south: Math.min(a.lat, b.lat),
    north: Math.max(a.lat, b.lat),
    west: Math.min(a.lon, b.lon),
    east: Math.max(a.lon, b.lon),
  };
}

export default function ElevationTool({ map }) {
  const [isAdmin, setIsAdmin] = useState(false);
  const [drawing, setDrawing] = useState(false);
  const [corner, setCorner] = useState(null); // first clicked corner { lat, lon }
  const [cursor, setCursor] = useState(null); // live mouse { lat, lon }
  const [box, setBox] = useState(null); // confirmed bbox { south, west, north, east }
  const [panelOpen, setPanelOpen] = useState(false);
  const [jobs, setJobs] = useState([]);
  const [teams, setTeams] = useState([]);
  const [form, setForm] = useState({ name: '', level: '0', groups: [] });
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);

  const drawingRef = useRef(drawing);
  drawingRef.current = drawing;
  const cornerRef = useRef(corner);
  cornerRef.current = corner;

  useEffect(() => {
    getMe().then((who) => setIsAdmin(who?.role === 'administrator'));
  }, []);

  const loadJobs = async () => {
    const r = await getElevationJobs();
    if (r) setJobs(r.jobs);
  };

  // Poll while the panel is visible and something is queued/running.
  useEffect(() => {
    if (!panelOpen && !box) return undefined;
    loadJobs();
    const t = setInterval(() => {
      if (jobs.some((j) => j.status === 'queued' || j.status === 'running')) loadJobs();
    }, 3000);
    return () => clearInterval(t);
  }, [panelOpen, box, jobs.some((j) => j.status === 'queued' || j.status === 'running')]);

  // --- preview rectangle, resilient to basemap style swaps -------------------
  useEffect(() => {
    if (!map || !isAdmin) return undefined;

    // addSource/addLayer THROW while a style is (re)loading ("Style is not
    // done loading"): TakMap hands the map to this component right after
    // construction, but MapLibre defers the style load to the next animation
    // frame — so the first ensure() can run against a not-yet-loaded style.
    // Unguarded, that throw aborted this effect (and the whole component, via
    // the error boundary) before the styledata listener was even registered.
    // Guard every style mutation and retry on the next 'idle', when the style
    // is guaranteed settled. (Same fix as MapDrawTools.jsx's fence overlay.)
    let disposed = false;
    let retryQueued = false;
    const queueRetry = () => {
      if (retryQueued || disposed) return;
      retryQueued = true;
      map.once('idle', () => {
        retryQueued = false;
        if (!disposed) ensure();
      });
    };

    const ensure = () => {
      try {
        if (!map.getSource(PREVIEW_SRC)) {
          map.addSource(PREVIEW_SRC, { type: 'geojson', data: boxFc(null) });
          map.addLayer({
            id: `${PREVIEW_SRC}-fill`, type: 'fill', source: PREVIEW_SRC,
            paint: { 'fill-color': AMBER, 'fill-opacity': 0.08 },
          });
          map.addLayer({
            id: `${PREVIEW_SRC}-line`, type: 'line', source: PREVIEW_SRC,
            paint: { 'line-color': AMBER, 'line-width': 2, 'line-dasharray': [3, 2] },
          });
        }
      } catch {
        queueRetry(); // style mid-load/swap — re-ensure once it settles
      }
    };
    ensure();
    map.on('style.load', ensure); // full style replacement (setStyle)
    map.on('styledata', ensure); // any style mutation / reload step
    return () => {
      disposed = true;
      map.off('style.load', ensure);
      map.off('styledata', ensure);
    };
  }, [map, isAdmin]);

  // A destroyed Map (React dev double-mount: TakMap removes the first
  // instance while our effects still hold it) throws from getSource — its
  // internal style is gone. Treat it as "no source yet"; the live instance's
  // own effect pass repopulates everything.
  const sourceOf = (id) => {
    try {
      return map ? map.getSource(id) : null;
    } catch {
      return null;
    }
  };

  useEffect(() => {
    const src = sourceOf(PREVIEW_SRC);
    if (!src) return;
    const live = corner && cursor ? toBox(corner, cursor) : null;
    src.setData(boxFc(box || live));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [map, corner, cursor, box]);

  // --- map interaction: DRAG a box (press one corner, drag, release) ----------
  // dragPan is disabled while armed (crosshair effect below) so the drag draws
  // the rectangle instead of panning. The start corner is held in a local so a
  // fast press-release still resolves even before the ref updates.
  useEffect(() => {
    if (!map) return undefined;
    let start = null;
    const onDown = (e) => {
      if (!drawingRef.current) return;
      start = { lat: e.lngLat.lat, lon: e.lngLat.lng };
      setCorner(start);
      setCursor(start);
    };
    const onMove = (e) => {
      if (drawingRef.current && start) {
        setCursor({ lat: e.lngLat.lat, lon: e.lngLat.lng });
      }
    };
    const onUp = (e) => {
      if (!drawingRef.current || !start) return;
      setBox(toBox(start, { lat: e.lngLat.lat, lon: e.lngLat.lng }));
      setDrawing(false);
      setCorner(null);
      setCursor(null);
      start = null;
    };
    map.on('mousedown', onDown);
    map.on('mousemove', onMove);
    map.on('mouseup', onUp);
    return () => {
      map.off('mousedown', onDown);
      map.off('mousemove', onMove);
      map.off('mouseup', onUp);
    };
  }, [map]);

  // Escape cancels an armed draw.
  useEffect(() => {
    const onKey = (e) => {
      if (e.key === 'Escape' && drawingRef.current) {
        setDrawing(false);
        setCorner(null);
        setCursor(null);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  // The roster's Tools tab arms the draw remotely (same window-event pattern
  // as 'fttak:create-at' in MapDrawTools). Admin-gated like the rail button —
  // the endpoint rejects non-admins anyway.
  useEffect(() => {
    if (!isAdmin) return undefined;
    const arm = () => {
      setPanelOpen(false);
      setFeedback(null);
      setBox(null);
      setCorner(null);
      setCursor(null);
      setDrawing(true);
      getTeams().then((t) => {
        if (Array.isArray(t)) setTeams(t);
      });
    };
    window.addEventListener('fttak:elevation-draw', arm);
    return () => window.removeEventListener('fttak:elevation-draw', arm);
  }, [isAdmin]);

  // Crosshair cursor while armed — and disable map panning so a drag draws the
  // box instead of dragging the map (re-enabled when the draw ends/cancels).
  useEffect(() => {
    if (!map || !drawing) return undefined;
    const canvas = map.getCanvas();
    const prev = canvas.style.cursor;
    canvas.style.cursor = 'crosshair';
    const dragWasEnabled = map.dragPan.isEnabled();
    map.dragPan.disable();
    return () => {
      canvas.style.cursor = prev;
      if (dragWasEnabled) map.dragPan.enable();
    };
  }, [map, drawing]);

  if (!isAdmin) return null;

  const resetDraft = () => {
    setDrawing(false);
    setCorner(null);
    setCursor(null);
    setBox(null);
  };

  const onRailClick = () => {
    if (drawing || box) {
      resetDraft();
      return;
    }
    setFeedback(null);
    setPanelOpen((v) => !v);
  };

  const armDraw = () => {
    setPanelOpen(false);
    setFeedback(null);
    resetDraft();
    setDrawing(true);
    getTeams().then((t) => {
      if (Array.isArray(t)) setTeams(t);
    });
  };

  const toggleGroup = (name) =>
    setForm((f) => ({
      ...f,
      groups: f.groups.includes(name) ? f.groups.filter((n) => n !== name) : [...f.groups, name],
    }));

  const tiles = tileCount(box);
  const approxMb = tiles ? tiles * MB_PER_TILE[Number(form.level)] : null;

  const submit = async (e) => {
    e.preventDefault();
    if (!box) return;
    setBusy(true);
    setFeedback(null);
    const res = await createElevationPackage({
      name: form.name.trim(),
      level: Number(form.level),
      ...box,
      groups: form.groups,
    });
    setBusy(false);
    if (res.ok) {
      resetDraft();
      setForm({ name: '', level: '0', groups: [] });
      setFeedback({ ok: true, msg: `Building ${res.body.name} — ${res.body.tilesTotal} tile(s) at DTED${res.body.level}.` });
      setPanelOpen(true);
      loadJobs();
      // Let the Tools-tab roster list (a separate component) learn about the
      // new job so its progress poll starts without waiting for a remount.
      window.dispatchEvent(new CustomEvent('fttak:elevation-changed'));
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const active = drawing || panelOpen || box != null;
  const hint = drawing
    ? (corner ? 'Click the opposite corner of the area · Esc cancels' : 'Click the first corner of the elevation area')
    : null;
  const recent = jobs.slice(0, 5);

  return (
    <>
      <button
        type="button"
        className={`map-rail__tool ${active ? 'map-rail__tool--active' : ''}`}
        onClick={onRailClick}
        title="Elevation — draw an area, build DTED terrain data for devices"
        aria-label="Elevation package"
      >
        ⛰
      </button>

      {hint && <div className="map-rail__hint">{hint}</div>}

      {panelOpen && !box && (
        <ElevationPanel title="Elevation packages" onClose={() => setPanelOpen(false)}>
          <div style={{ display: 'grid', gap: 10 }}>
            <div style={{ fontSize: 13 }}>
              Draw an area to build DTED terrain from Copernicus GLO-30. The build makes
              the data — add it to a data package or mission afterwards (Tools tab) to sync it to devices.
            </div>
            {feedback && (
              <div style={{ fontSize: 12, color: feedback.ok ? '#35c3b0' : '#ef4444' }}>{feedback.msg}</div>
            )}
            {recent.length > 0 && (
              <div style={{ fontSize: 12, display: 'grid', gap: 4 }}>
                {recent.map((j) => (
                  <div key={j.id} style={{ display: 'flex', gap: 6, alignItems: 'baseline' }}>
                    <span style={{ opacity: 0.85, flex: 1, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                      {j.name} · DTED{j.level}
                    </span>
                    <span style={{ opacity: 0.7 }}>
                      {j.status === 'running' || j.status === 'queued'
                        ? `${j.tilesDone}/${j.tilesTotal}${j.stage ? ` ${j.stage}` : ''}`
                        : j.status === 'done' ? 'done · add in Tools' : j.status}
                    </span>
                    {(j.status === 'running' || j.status === 'queued') && (
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        onClick={() => cancelElevationJob(j.id).then(loadJobs)}
                      >
                        ✕
                      </button>
                    )}
                  </div>
                ))}
              </div>
            )}
            <div className="form-actions">
              <button className="btn btn--sm" type="button" onClick={armDraw}>Draw area on map</button>
            </div>
          </div>
        </ElevationPanel>
      )}

      {box && (
        <ElevationPanel title="Build DTED terrain" onClose={resetDraft}>
          <form className="form" onSubmit={submit}>
            <div style={{ fontSize: 12, opacity: 0.8, marginBottom: 6 }}>
              {box.south.toFixed(3)},{box.west.toFixed(3)} → {box.north.toFixed(3)},{box.east.toFixed(3)}
              {tiles != null && <> · {tiles} tile{tiles === 1 ? '' : 's'}, ≈{approxMb < 1 ? approxMb.toFixed(2) : Math.round(approxMb)} MB</>}
            </div>
            <label className="field">
              <span className="field__label">Name</span>
              <input
                className="field__input"
                autoFocus
                required
                value={form.name}
                onChange={(ev) => setForm({ ...form, name: ev.target.value })}
                placeholder="AO elevation"
              />
            </label>
            <label className="field">
              <span className="field__label">DTED level</span>
              <select
                className="field__input"
                value={form.level}
                onChange={(ev) => setForm({ ...form, level: ev.target.value })}
              >
                {LEVELS.map((l) => <option key={l.value} value={l.value}>{l.label}</option>)}
              </select>
            </label>
            <div className="field">
              <span className="field__label">Groups (empty = public)</span>
              <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 4 }}>
                {teams.length === 0 && <span style={{ fontSize: 12, opacity: 0.7 }}>No teams defined.</span>}
                {teams.map((g) => (
                  <label key={g.name} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, cursor: 'pointer' }}>
                    <input type="checkbox" checked={form.groups.includes(g.name)} onChange={() => toggleGroup(g.name)} />
                    {g.name}
                  </label>
                ))}
              </div>
            </div>
            {feedback && !feedback.ok && (
              <div style={{ fontSize: 12, color: '#ef4444' }}>{feedback.msg}</div>
            )}
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy || !form.name.trim()}>
                {busy ? 'Queuing…' : 'Build DTED'}
              </button>
              <button className="btn btn--ghost" type="button" onClick={resetDraft}>Cancel</button>
            </div>
          </form>
        </ElevationPanel>
      )}
    </>
  );
}

// A floating card anchored beside the map rail (same look as DrawPanel).
function ElevationPanel({ title, onClose, children, width = 300 }) {
  return (
    <div
      style={{
        position: 'absolute', top: 12, left: 60, zIndex: 20, width,
        background: 'var(--panel, #11191f)', border: '1px solid var(--line, #26303a)',
        borderRadius: 10, padding: 14, boxShadow: '0 10px 30px rgba(0,0,0,0.45)',
      }}
    >
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 8 }}>
        <strong style={{ fontSize: 14 }}>{title}</strong>
        <button type="button" className="btn btn--ghost btn--sm" onClick={onClose} aria-label="Close">✕</button>
      </div>
      {children}
    </div>
  );
}
