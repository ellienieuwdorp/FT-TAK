import { useEffect, useRef, useState } from 'react';
import { getPlugins, getPluginSettings, savePluginSettings, togglePlugin } from '../api.js';
import { useConfirm } from './ConfirmDialog.jsx';

// Operator map tool for the built-in Focus Area plugin (server-wide ingest
// gate). One rail button opens a status panel (current areas, enabled state,
// clear), and arms a draw mode — BOX (default): click one corner → move for the
// opposite edge → click to set; CIRCLE: click centre → move for radius → click
// to set. The confirm panel saves a `bbox: south, west, north, east` or
// `circle: lat, lon, radiusKm` line into the plugin's `areas` setting (PUT
// merges per-key, so typePrefixes/pluginSourcesOnly are untouched). The focus
// area renders as a dashed cyan overlay.
//
// Self-contained like MapDrawTools: owns its rail button, map interactions,
// preview + overlay sources, and the panels.

const PLUGIN_ID = 'focus-area';
const AREA_SRC = 'fttak-focus-area';
const AREA_PREVIEW_SRC = 'fttak-focus-preview';
const CYAN = '#22d3ee';

// A bounding box from two clicked corners (order-independent).
function bboxFromCorners(a, b) {
  return {
    south: Math.min(a.lat, b.lat),
    north: Math.max(a.lat, b.lat),
    west: Math.min(a.lon, b.lon),
    east: Math.max(a.lon, b.lon),
  };
}

// Closed [lon,lat] ring for a bbox (same winding MapDrawTools uses for shapes).
function bboxRing(b) {
  return [
    [b.west, b.south], [b.east, b.south], [b.east, b.north], [b.west, b.north], [b.west, b.south],
  ];
}

function haversineM(aLat, aLon, bLat, bLon) {
  const R = 6371000;
  const toRad = (x) => (x * Math.PI) / 180;
  const dLat = toRad(bLat - aLat);
  const dLon = toRad(bLon - aLon);
  const h =
    Math.sin(dLat / 2) ** 2 + Math.cos(toRad(aLat)) * Math.cos(toRad(bLat)) * Math.sin(dLon / 2) ** 2;
  return 2 * R * Math.asin(Math.sqrt(h));
}

// Parse the plugin's `areas` textarea the way FocusAreaPlugin does:
//   circle: lat, lon, radiusKm   ·   bbox: south, west, north, east
// (bare 4-number lines count as bbox; '#' lines and blanks are skipped).
// A trailing `# name` on an area line labels it (shown instead of the shape
// type). Exported for the roster's Tools tab, which shows the same status.
export function parseAreas(text) {
  const areas = [];
  for (const raw of String(text || '').split('\n')) {
    let line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    let name = '';
    const hash = line.indexOf('#');
    if (hash > 0) {
      name = line.slice(hash + 1).trim();
      line = line.slice(0, hash).trim();
    }
    const isCircle = /^circle/i.test(line);
    const numbersPart = line.includes(':') ? line.slice(line.indexOf(':') + 1) : line;
    // Match the C# parser exactly (blank parts are NOT zero; bad bboxes are
    // rejected) — otherwise the UI shows areas/LIVE for lines the backend
    // dropped and the gate is silently off.
    const nums = numbersPart.split(',').map((p) => {
      const t = p.trim();
      return t === '' ? NaN : Number(t);
    });
    if (isCircle && nums.length === 3 && nums.every(Number.isFinite) && nums[2] > 0) {
      areas.push({ kind: 'circle', lat: nums[0], lon: nums[1], radiusKm: nums[2], name });
    } else if (!isCircle && nums.length === 4 && nums.every(Number.isFinite)
        && nums[0] <= nums[2] && nums[1] <= nums[3]) {
      areas.push({ kind: 'bbox', south: nums[0], west: nums[1], north: nums[2], east: nums[3], name });
    }
  }
  return areas;
}

// Any component that mutates the focus-area settings announces it here; the
// map tool AND the roster's Tools tab both listen and re-fetch, so the two
// views (and the map overlay) never go stale against each other.
export function notifyFocusChanged() {
  window.dispatchEvent(new CustomEvent('fttak:focus-changed'));
}

// Strip a `# name` label from one stored area line, if present.
function stripName(line) {
  const hash = line.indexOf('#');
  return hash > 0 ? line.slice(0, hash).trimEnd() : line;
}

// Rewrite the Nth parsed area's trailing `# name` label (empty name removes
// the label). Comment and unparseable lines are untouched. Exported for the
// roster's Tools tab (per-area rename).
export function renameAreaLine(text, index, name) {
  let seen = 0;
  const out = [];
  for (const raw of String(text || '').split('\n')) {
    if (parseAreas(raw).length === 1) {
      if (seen === index) {
        seen += 1;
        const base = stripName(raw.trim());
        const clean = String(name || '').replace(/[#\n]/g, ' ').trim();
        out.push(clean ? `${base} # ${clean}` : base);
        continue;
      }
      seen += 1;
    }
    out.push(raw);
  }
  return out.join('\n').trim();
}

// Rewrite the raw `areas` text without the Nth parsed area. Comment and
// unparseable lines are preserved; only the index-th line that parses as an
// area is dropped. Exported for the roster's Tools tab (per-area remove).
export function removeAreaLine(text, index) {
  let seen = 0;
  const kept = [];
  for (const raw of String(text || '').split('\n')) {
    if (parseAreas(raw).length === 1) {
      if (seen === index) {
        seen += 1;
        continue; // drop this area line
      }
      seen += 1;
    }
    kept.push(raw);
  }
  return kept.join('\n').trim();
}

// Geodesic circle ring (circle areas + the circle draw preview).
function circleRing(lat, lon, radiusM, segments = 72) {
  const R = 6371000;
  const d = radiusM / R;
  const latR = (lat * Math.PI) / 180;
  const lonR = (lon * Math.PI) / 180;
  const ring = [];
  for (let i = 0; i <= segments; i++) {
    const brng = (2 * Math.PI * i) / segments;
    const lat2 = Math.asin(Math.sin(latR) * Math.cos(d) + Math.cos(latR) * Math.sin(d) * Math.cos(brng));
    const lon2 =
      lonR + Math.atan2(Math.sin(brng) * Math.sin(d) * Math.cos(latR), Math.cos(d) - Math.sin(latR) * Math.sin(lat2));
    ring.push([(lon2 * 180) / Math.PI, (lat2 * 180) / Math.PI]);
  }
  return ring;
}

function areasToGeoJson(areas) {
  const features = [];
  for (const a of areas) {
    const ring = a.kind === 'circle' ? circleRing(a.lat, a.lon, a.radiusKm * 1000) : bboxRing(a);
    features.push({ type: 'Feature', geometry: { type: 'Polygon', coordinates: [ring] }, properties: {} });
  }
  return { type: 'FeatureCollection', features };
}

function emptyFc() {
  return { type: 'FeatureCollection', features: [] };
}

export default function FocusAreaTool({ map }) {
  const confirm = useConfirm();
  const [drawing, setDrawing] = useState(false);
  const [drawMode, setDrawMode] = useState('box'); // 'box' | 'circle' — box is the default
  const [corner, setCorner] = useState(null); // first click: box corner / circle centre { lat, lon }
  const [box, setBox] = useState(null); // live/previewed bbox while box-drawing
  const [radius, setRadius] = useState(0); // live radius (m) while circle-drawing
  // Confirm form: { kind:'box', south, west, north, east } | { kind:'circle', lat, lon, radius } | null
  const [form, setForm] = useState(null);
  const [panelOpen, setPanelOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);

  // Plugin state: enabled flag from the list, parsed areas + EUD mode from
  // its settings.
  const [enabled, setEnabled] = useState(false);
  const [available, setAvailable] = useState(true); // plugin known to the host
  const [areas, setAreas] = useState([]);
  const [applyToEuds, setApplyToEuds] = useState(false);
  const areasRef = useRef([]);
  areasRef.current = areas;

  const drawingRef = useRef(drawing);
  drawingRef.current = drawing;
  const drawModeRef = useRef(drawMode);
  drawModeRef.current = drawMode;
  const cornerRef = useRef(corner);
  cornerRef.current = corner;

  const refresh = async () => {
    const [settings, plugins] = await Promise.all([getPluginSettings(PLUGIN_ID), getPlugins()]);
    if (settings) {
      setAreas(parseAreas(settings.values?.areas));
      const v = settings.values?.applyToEuds;
      setApplyToEuds(v === true || v === 'true');
    }
    setAvailable(settings != null);
    const row = Array.isArray(plugins) ? plugins.find((p) => p.id === PLUGIN_ID) : null;
    if (row) setEnabled(row.enabled === true && row.removed !== true);
  };

  useEffect(() => {
    refresh();
    // Re-fetch whenever ANY focus-area view mutates the settings (add/remove/
    // rename/clear from the roster or this tool) — keeps the overlay live.
    const onChanged = () => refresh();
    window.addEventListener('fttak:focus-changed', onChanged);
    return () => window.removeEventListener('fttak:focus-changed', onChanged);
  }, []);

  // --- overlay (dashed cyan box), resilient to basemap style swaps -----------
  useEffect(() => {
    if (!map) return undefined;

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
        const refill = !map.getSource(AREA_SRC); // style swap wiped our sources
        if (!map.getSource(AREA_SRC)) {
          map.addSource(AREA_SRC, { type: 'geojson', data: emptyFc() });
          map.addLayer({
            id: `${AREA_SRC}-fill`, type: 'fill', source: AREA_SRC,
            paint: { 'fill-color': CYAN, 'fill-opacity': 0.04 },
          });
          map.addLayer({
            id: `${AREA_SRC}-line`, type: 'line', source: AREA_SRC,
            paint: {
              'line-color': CYAN, 'line-width': 2.5,
              'line-dasharray': [3, 2], 'line-opacity': 0.9,
            },
          });
        }
        if (!map.getSource(AREA_PREVIEW_SRC)) {
          map.addSource(AREA_PREVIEW_SRC, { type: 'geojson', data: emptyFc() });
          map.addLayer({
            id: `${AREA_PREVIEW_SRC}-fill`, type: 'fill', source: AREA_PREVIEW_SRC,
            paint: { 'fill-color': CYAN, 'fill-opacity': 0.1 },
          });
          map.addLayer({
            id: `${AREA_PREVIEW_SRC}-line`, type: 'line', source: AREA_PREVIEW_SRC,
            paint: { 'line-color': CYAN, 'line-width': 2, 'line-dasharray': [3, 2] },
          });
        }

        // A style swap recreated the sources EMPTY — re-push the current areas
        // immediately instead of waiting for the next refresh.
        if (refill) {
          const src = map.getSource(AREA_SRC);
          if (src) src.setData(areasToGeoJson(areasRef.current));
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
  }, [map]);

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

  // Push the stored focus areas into the overlay when they change.
  useEffect(() => {
    const src = sourceOf(AREA_SRC);
    if (src) src.setData(areasToGeoJson(areas));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [map, areas]);

  // Live preview while drawing (and while the confirm form is open): the box
  // so far, or the circle so far — whichever the form/draft describes.
  useEffect(() => {
    const src = sourceOf(AREA_PREVIEW_SRC);
    if (!src) return;
    let ring = null;
    if (form) {
      ring = form.kind === 'circle' ? circleRing(form.lat, form.lon, form.radius) : bboxRing(form);
    } else if (box) {
      ring = bboxRing(box);
    } else if (corner && radius > 0) {
      ring = circleRing(corner.lat, corner.lon, radius);
    }
    if (ring) {
      src.setData({
        type: 'FeatureCollection',
        features: [{
          type: 'Feature',
          geometry: { type: 'Polygon', coordinates: [ring] },
          properties: {},
        }],
      });
    } else {
      src.setData(emptyFc());
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [map, box, corner, radius, form]);

  // --- map interaction: box = corner → opposite corner · circle = centre →
  // radius. The first click anchors (corner/centre), the second confirms.
  useEffect(() => {
    if (!map) return undefined;

    const onClick = (e) => {
      if (!drawingRef.current) return;
      const pt = { lat: e.lngLat.lat, lon: e.lngLat.lng };
      if (!cornerRef.current) {
        setCorner(pt);
        setBox(null);
        setRadius(0);
      } else if (drawModeRef.current === 'circle') {
        const c = cornerRef.current;
        const r = Math.max(100, Math.round(haversineM(c.lat, c.lon, pt.lat, pt.lon)));
        setRadius(r);
        setForm({ kind: 'circle', lat: c.lat, lon: c.lon, radius: r });
        setDrawing(false);
      } else {
        const b = bboxFromCorners(cornerRef.current, pt);
        setForm({ kind: 'box', ...b });
        setBox(b);
        setDrawing(false);
      }
    };

    const onMove = (e) => {
      if (!drawingRef.current || !cornerRef.current) return;
      const c = cornerRef.current;
      if (drawModeRef.current === 'circle') {
        setRadius(Math.round(haversineM(c.lat, c.lon, e.lngLat.lat, e.lngLat.lng)));
      } else {
        setBox(bboxFromCorners(c, { lat: e.lngLat.lat, lon: e.lngLat.lng }));
      }
    };

    map.on('click', onClick);
    map.on('mousemove', onMove);
    return () => {
      map.off('click', onClick);
      map.off('mousemove', onMove);
    };
  }, [map]);

  // Escape cancels an armed draw.
  useEffect(() => {
    const onKey = (e) => {
      if (e.key === 'Escape' && drawingRef.current) {
        setDrawing(false);
        setCorner(null);
        setBox(null);
        setRadius(0);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  const resetDraft = () => {
    setDrawing(false);
    setCorner(null);
    setBox(null);
    setRadius(0);
    setForm(null);
  };

  // The roster's Tools tab arms the draw remotely (same window-event pattern
  // as 'fttak:create-at' in MapDrawTools). Arms the panel's last-chosen mode
  // (box by default).
  useEffect(() => {
    const arm = () => {
      setPanelOpen(false);
      setFeedback(null);
      setCorner(null);
      setBox(null);
      setRadius(0);
      setForm(null);
      setDrawing(true);
    };
    window.addEventListener('fttak:focus-draw', arm);
    return () => window.removeEventListener('fttak:focus-draw', arm);
  }, []);

  // Crosshair cursor while armed.
  useEffect(() => {
    if (!map || !drawing) return undefined;
    const canvas = map.getCanvas();
    const prev = canvas.style.cursor;
    canvas.style.cursor = 'crosshair';
    return () => { canvas.style.cursor = prev; };
  }, [map, drawing]);

  const onRailClick = () => {
    if (drawing || form) {
      resetDraft();
      return;
    }
    setFeedback(null);
    setPanelOpen((v) => {
      if (!v) refresh();
      return !v;
    });
  };

  const armDraw = (kind) => {
    const mode = kind === 'circle' || kind === 'box' ? kind : drawModeRef.current;
    setDrawMode(mode);
    setPanelOpen(false);
    setFeedback(null);
    setCorner(null);
    setBox(null);
    setRadius(0);
    setForm(null);
    setDrawing(true);
  };

  // Save the drawn box/circle into the plugin's `areas` setting. Default is
  // APPEND (multiple focus areas — events inside ANY area are kept); `replace`
  // rewrites the list to just the new line. Appends read-modify-write against
  // a fresh GET so a concurrent edit isn't clobbered; the other settings keys
  // are left untouched by the PUT merge.
  const save = async (andEnable, replace = false) => {
    if (!form) return;
    setBusy(true);
    setFeedback(null);
    let line = form.kind === 'circle'
      ? `circle: ${form.lat.toFixed(5)}, ${form.lon.toFixed(5)}, ${Math.max(0.01, Number((form.radius / 1000).toFixed(3)))}`
      : `bbox: ${form.south.toFixed(5)}, ${form.west.toFixed(5)}, ${form.north.toFixed(5)}, ${form.east.toFixed(5)}`;
    const label = String(form.name || '').replace(/[#\n]/g, ' ').trim();
    if (label) line += ` # ${label}`;
    let next = line;
    if (!replace) {
      const fresh = await getPluginSettings(PLUGIN_ID);
      if (fresh == null) {
        // Failed fetch: appending to a stale/empty snapshot could silently
        // drop every other area — abort instead.
        setBusy(false);
        setFeedback({ ok: false, msg: 'Could not load current areas — nothing saved. Try again.' });
        return;
      }
      const existing = (fresh.values?.areas ?? '').trim();
      next = existing ? `${existing}\n${line}` : line;
    }
    const res = await savePluginSettings(PLUGIN_ID, { areas: next });
    let ok = res.ok;
    if (ok && andEnable && !enabled) {
      ok = (await togglePlugin(PLUGIN_ID)).ok;
    }
    setBusy(false);
    if (ok) {
      resetDraft();
      setFeedback({
        ok: true,
        msg: replace
          ? 'Focus areas replaced.'
          : andEnable ? 'Focus area added and plugin enabled.' : 'Focus area added.',
      });
      notifyFocusChanged();
    } else {
      setFeedback({
        ok: false,
        msg: res.status === 403 ? 'Save failed — admin role required.' : res.body?.error || 'Save failed.',
      });
    }
  };

  // Remove one area from the list (read-modify-write; comments and other
  // lines survive). Removing the last area turns the gate off.
  const removeArea = async (index) => {
    setBusy(true);
    setFeedback(null);
    const fresh = await getPluginSettings(PLUGIN_ID);
    if (fresh?.values?.areas == null) {
      setBusy(false);
      setFeedback({ ok: false, msg: 'Could not load current areas — nothing changed. Try again.' });
      return;
    }
    const next = removeAreaLine(fresh.values.areas, index);
    const res = await savePluginSettings(PLUGIN_ID, { areas: next });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: next.trim() ? 'Area removed.' : 'Last area removed — gate off.' });
      notifyFocusChanged();
    } else {
      setFeedback({
        ok: false,
        msg: res.status === 403 ? 'Remove failed — admin role required.' : res.body?.error || 'Remove failed.',
      });
    }
  };

  // Rename one area (its trailing `# name` label; empty clears the label).
  const renameArea = async (index, current) => {
    // eslint-disable-next-line no-alert
    const name = window.prompt('Area name (empty clears it):', current || '');
    if (name == null) return;
    setBusy(true);
    setFeedback(null);
    const fresh = await getPluginSettings(PLUGIN_ID);
    if (fresh?.values?.areas == null) {
      setBusy(false);
      setFeedback({ ok: false, msg: 'Could not load current areas — nothing changed. Try again.' });
      return;
    }
    const next = renameAreaLine(fresh.values.areas, index, name);
    const res = await savePluginSettings(PLUGIN_ID, { areas: next });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: name.trim() ? 'Area renamed.' : 'Area name cleared.' });
      notifyFocusChanged();
    } else {
      setFeedback({
        ok: false,
        msg: res.status === 403 ? 'Rename failed — admin role required.' : res.body?.error || 'Rename failed.',
      });
    }
  };

  // Toggle the plugin's "also filter connected EUDs" setting (merge-save
  // leaves areas/typePrefixes untouched). Devices outside the area stop
  // reaching the map AND team PLI loses its stay-visible exemption.
  const toggleEuds = async () => {
    const next = !applyToEuds;
    setBusy(true);
    setFeedback(null);
    const res = await savePluginSettings(PLUGIN_ID, { applyToEuds: next });
    setBusy(false);
    if (res.ok) {
      setApplyToEuds(next);
      notifyFocusChanged();
      setFeedback({
        ok: true,
        msg: next
          ? 'Connected EUDs are now filtered too — out-of-area devices leave the map.'
          : 'Connected EUDs exempt again — team PLI stays visible outside the area.',
      });
    } else {
      setFeedback({
        ok: false,
        msg: res.status === 403 ? 'Save failed — admin role required.' : res.body?.error || 'Save failed.',
      });
    }
  };

  const clearArea = async () => {
    if (!(await confirm('Clear ALL focus areas? The ingest gate turns off and all traffic flows again.'))) return;
    setBusy(true);
    const res = await savePluginSettings(PLUGIN_ID, { areas: '' });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'Focus area cleared — gate off.' });
      notifyFocusChanged();
    } else {
      setFeedback({
        ok: false,
        msg: res.status === 403 ? 'Clear failed — admin role required.' : res.body?.error || 'Clear failed.',
      });
    }
  };

  const gateLive = enabled && areas.length > 0;
  const active = drawing || panelOpen || form != null || gateLive;
  const hint = drawing
    ? drawMode === 'circle'
      ? (corner ? 'Move and click again to set the focus radius · Esc cancels' : 'Click the map to set the focus area centre')
      : (corner ? 'Move and click the opposite corner to set the box · Esc cancels' : 'Click the map to set the first corner of the focus box')
    : null;

  const fmtArea = (a) => {
    const shape = a.kind === 'circle'
      ? `circle · ${a.lat.toFixed(3)}, ${a.lon.toFixed(3)} · ${a.radiusKm} km`
      : `box · ${a.south.toFixed(3)},${a.west.toFixed(3)} → ${a.north.toFixed(3)},${a.east.toFixed(3)}`;
    return a.name ? `${a.name} · ${shape}` : shape;
  };

  // Approximate box span in km (for the confirm readout).
  const boxSpanKm = (b) => {
    const midLat = (b.south + b.north) / 2;
    const h = (b.north - b.south) * 111.32;
    const w = (b.east - b.west) * 111.32 * Math.cos((midLat * Math.PI) / 180);
    return { w: Math.abs(w), h: Math.abs(h) };
  };

  return (
    <>
      <button
        type="button"
        className={`map-rail__tool ${active ? 'map-rail__tool--active' : ''}`}
        onClick={onRailClick}
        title={gateLive
          ? 'Focus area — ingest gate LIVE (events outside the area are dropped)'
          : 'Focus area — draw a server-wide ingest gate (box or circle)'}
        aria-label="Focus area"
      >
        ◎
      </button>

      {hint && <div className="map-rail__hint">{hint}</div>}

      {panelOpen && !form && (
        <FocusPanel title="Focus area" onClose={() => setPanelOpen(false)}>
          {!available ? (
            <div style={{ fontSize: 13, opacity: 0.7 }}>
              The Focus Area plugin is not installed on this server.
            </div>
          ) : (
            <div style={{ display: 'grid', gap: 10 }}>
              <div style={{ fontSize: 13 }}>
                Server-wide ingest gate: positioned events outside the focus area are dropped
                before they reach the map or TAK clients.
              </div>
              <div style={{ fontSize: 12 }}>
                <span style={{ opacity: 0.7 }}>Status: </span>
                <b style={{ color: gateLive ? CYAN : undefined }}>
                  {gateLive ? 'LIVE' : enabled ? 'enabled · no area set (gate off)' : 'plugin disabled'}
                </b>
              </div>
              {areas.length > 0 && (
                <div style={{ fontSize: 12, display: 'grid', gap: 2 }}>
                  {areas.map((a, i) => (
                    // eslint-disable-next-line react/no-array-index-key
                    <div key={i} style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                      <span style={{ flex: 1, minWidth: 0, opacity: 0.85 }}>{fmtArea(a)}</span>
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        title="Rename this area"
                        aria-label={`Rename focus area ${i + 1}`}
                        disabled={busy}
                        onClick={() => renameArea(i, a.name)}
                      >
                        ✎
                      </button>
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        title="Remove this area"
                        aria-label={`Remove focus area ${i + 1}`}
                        disabled={busy}
                        onClick={() => removeArea(i)}
                      >
                        ✕
                      </button>
                    </div>
                  ))}
                </div>
              )}
              <label style={{ display: 'flex', alignItems: 'flex-start', gap: 8, fontSize: 12, cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={applyToEuds}
                  disabled={busy}
                  onChange={toggleEuds}
                  style={{ marginTop: 2 }}
                />
                <span>
                  Also filter connected EUDs
                  <span style={{ display: 'block', opacity: 0.6 }}>
                    Devices and team PLI outside the area are hidden too — your own
                    team disappears when they leave it.
                  </span>
                </span>
              </label>
              {feedback && (
                <div style={{ fontSize: 12, color: feedback.ok ? '#35c3b0' : '#ef4444' }}>{feedback.msg}</div>
              )}
              <div className="form-actions" style={{ flexWrap: 'wrap' }}>
                <button className="btn btn--sm" type="button" onClick={() => armDraw('box')}>
                  Draw box
                </button>
                <button className="btn btn--ghost btn--sm" type="button" onClick={() => armDraw('circle')}>
                  Draw circle
                </button>
                {areas.length > 0 && (
                  <button className="btn btn--ghost btn--sm" type="button" disabled={busy} onClick={clearArea}>
                    Clear focus area
                  </button>
                )}
              </div>
            </div>
          )}
        </FocusPanel>
      )}

      {form && (
        <FocusPanel title="Set focus area" onClose={resetDraft}>
          <form
            className="form"
            onSubmit={(e) => {
              e.preventDefault();
              save(!enabled);
            }}
          >
            {form.kind === 'circle' ? (
              <>
                <div style={{ fontSize: 12, opacity: 0.85, marginBottom: 6 }}>
                  <span style={{ opacity: 0.7 }}>Centre&nbsp;</span>
                  {form.lat.toFixed(4)}, {form.lon.toFixed(4)}
                  {areas.length > 0 && <> · adds to {areas.length} existing area{areas.length > 1 ? 's' : ''}</>}
                </div>
                <label className="field">
                  <span className="field__label">Radius (km)</span>
                  <input
                    className="field__input"
                    type="number"
                    min="0.1"
                    step="0.1"
                    autoFocus
                    value={Number((form.radius / 1000).toFixed(3))}
                    onChange={(ev) => {
                      const km = Math.max(0.1, Number(ev.target.value) || 0);
                      setForm({ ...form, radius: Math.round(km * 1000) });
                    }}
                  />
                </label>
              </>
            ) : (
              <div style={{ fontSize: 12, opacity: 0.85, display: 'grid', gap: 4, marginBottom: 8 }}>
                <div>
                  <span style={{ opacity: 0.7 }}>SW&nbsp;</span>
                  {form.south.toFixed(4)}, {form.west.toFixed(4)}
                </div>
                <div>
                  <span style={{ opacity: 0.7 }}>NE&nbsp;</span>
                  {form.north.toFixed(4)}, {form.east.toFixed(4)}
                </div>
                <div style={{ opacity: 0.7 }}>
                  ≈ {boxSpanKm(form).w.toFixed(1)} × {boxSpanKm(form).h.toFixed(1)} km
                  {areas.length > 0 && <> · adds to {areas.length} existing area{areas.length > 1 ? 's' : ''}</>}
                </div>
              </div>
            )}
            <label className="field">
              <span className="field__label">Name (optional)</span>
              <input
                className="field__input"
                type="text"
                placeholder="e.g. Harbour approach"
                value={form.name || ''}
                onChange={(ev) => setForm({ ...form, name: ev.target.value })}
              />
            </label>
            {feedback && !feedback.ok && (
              <div style={{ fontSize: 12, color: '#ef4444' }}>{feedback.msg}</div>
            )}
            <div className="form-actions" style={{ flexWrap: 'wrap' }}>
              <button className="btn" type="submit" disabled={busy}>
                {busy ? 'Saving…' : enabled ? 'Add area' : 'Add & enable'}
              </button>
              {!enabled && (
                <button className="btn btn--ghost" type="button" disabled={busy} onClick={() => save(false)}>
                  Add only
                </button>
              )}
              {areas.length > 0 && (
                <button
                  className="btn btn--ghost"
                  type="button"
                  disabled={busy}
                  title={`Replace all ${areas.length} existing area${areas.length > 1 ? 's' : ''} with this one`}
                  onClick={() => save(!enabled, true)}
                >
                  Replace all
                </button>
              )}
              <button className="btn btn--ghost" type="button" onClick={() => armDraw(form.kind)}>Redraw</button>
              <button className="btn btn--ghost" type="button" onClick={resetDraft}>Cancel</button>
            </div>
          </form>
        </FocusPanel>
      )}
    </>
  );
}

// A floating card anchored beside the map rail (same look as DrawPanel).
function FocusPanel({ title, onClose, children, width = 300 }) {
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
