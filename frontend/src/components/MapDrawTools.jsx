import { useEffect, useRef, useState } from 'react';
import { createGeofence, getGeofences, updateGeofence, deleteGeofence, broadcastGeofence, getZoneNotifies, setZoneNotify, createCasevac, getCasevacs, deleteCasevac, createShape, sendCot } from '../api.js';
import { casevacUrgency, relativeTime } from '../format.js';
import { getSettings, useSettings } from '../settings.js';

// Operator-map drawing tools: draw a geofence (click centre, move for radius,
// click to set) and drop a CasEvac (click to place, fill the 9-line). Both POST
// to the existing APIs; the created objects render visually — casevacs round-trip
// as b-r-f-h-c CoT pins automatically, and geofences are drawn by the overlay
// this component manages (nothing else draws fences on the map).
//
// Self-contained on purpose: it owns its rail buttons, map interactions, preview,
// the geofence GeoJSON overlay, and both forms, so the host map only has to render
// it once with the live `map` instance.

const FENCE_SRC = 'fttak-geofences';
const PREVIEW_SRC = 'fttak-fence-preview';

/** User label-size factor from Map settings (labelSize percent, 50–200). */
function labelSizeFactor() {
  return Math.min(2, Math.max(0.5, (Number(getSettings().labelSize) || 100) / 100));
}

// Geodesic circle ring as [lon,lat] pairs (matches the map's u-d-c-c circles).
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

function haversineM(aLat, aLon, bLat, bLon) {
  const R = 6371000;
  const toRad = (x) => (x * Math.PI) / 180;
  const dLat = toRad(bLat - aLat);
  const dLon = toRad(bLon - aLon);
  const h =
    Math.sin(dLat / 2) ** 2 + Math.cos(toRad(aLat)) * Math.cos(toRad(bLat)) * Math.sin(dLon / 2) ** 2;
  return 2 * R * Math.asin(Math.sqrt(h));
}

/** Initial bearing a→b in degrees clockwise from true north (0..360). */
function bearingDeg(aLat, aLon, bLat, bLon) {
  const toRad = (x) => (x * Math.PI) / 180;
  const dLon = toRad(bLon - aLon);
  const y = Math.sin(dLon) * Math.cos(toRad(bLat));
  const x =
    Math.cos(toRad(aLat)) * Math.sin(toRad(bLat)) -
    Math.sin(toRad(aLat)) * Math.cos(toRad(bLat)) * Math.cos(dLon);
  return ((Math.atan2(y, x) * 180) / Math.PI + 360) % 360;
}

/**
 * Geodesic-approx ellipse ring as [lon,lat] pairs: semi-axes in metres,
 * heading in degrees clockwise from true north (matches TakMap's u-d-c-e
 * rendering, so the preview is exactly what everyone will see).
 */
function ellipseRing(lat, lon, semiMajorM, semiMinorM, headingDeg, segments = 64) {
  const R = 6371000;
  const latR = (lat * Math.PI) / 180;
  const lonR = (lon * Math.PI) / 180;
  const head = ((headingDeg || 0) * Math.PI) / 180;
  const ring = [];
  for (let i = 0; i <= segments; i++) {
    const t = (2 * Math.PI * i) / segments;
    const x = semiMajorM * Math.cos(t);
    const y = semiMinorM * Math.sin(t);
    const d = Math.hypot(x, y) / R;
    const brng = head + Math.atan2(y, x);
    const lat2 = Math.asin(Math.sin(latR) * Math.cos(d) + Math.cos(latR) * Math.sin(d) * Math.cos(brng));
    const lon2 =
      lonR + Math.atan2(Math.sin(brng) * Math.sin(d) * Math.cos(latR), Math.cos(d) - Math.sin(latR) * Math.sin(lat2));
    ring.push([(lon2 * 180) / Math.PI, (lat2 * 180) / Math.PI]);
  }
  return ring;
}

/** Axis-aligned rectangle corners from two opposite corners (clockwise). */
function rectCornersFrom(a, b) {
  return [
    { lat: a.lat, lon: a.lon },
    { lat: a.lat, lon: b.lon },
    { lat: b.lat, lon: b.lon },
    { lat: b.lat, lon: a.lon },
  ];
}

/** Closed [lon,lat] ring over a corner list (for the preview overlay). */
function cornersToRing(corners) {
  const ring = corners.map((c) => [c.lon, c.lat]);
  ring.push(ring[0]);
  return ring;
}

// Thin quads along a ring's edges — the footprint the 3D wall layer extrudes.
// fill-extrusion can only raise whole polygons (the disc would become a solid
// cylinder), so the "wall" is the boundary swept into ~10 m-wide segments.
function wallQuads(ring, props) {
  const quads = [];
  const half = 5; // metres either side of the boundary line
  for (let i = 0; i < ring.length - 1; i++) {
    const [lon1, lat1] = ring[i];
    const [lon2, lat2] = ring[i + 1];
    const mLat = 111320;
    const mLon = 111320 * Math.max(0.2, Math.cos((lat1 * Math.PI) / 180));
    const ex = (lon2 - lon1) * mLon;
    const ey = (lat2 - lat1) * mLat;
    const len = Math.hypot(ex, ey);
    if (!len) continue;
    const nx = ((-ey / len) * half) / mLon;
    const ny = ((ex / len) * half) / mLat;
    quads.push({
      type: 'Feature',
      geometry: {
        type: 'Polygon',
        coordinates: [[
          [lon1 + nx, lat1 + ny], [lon2 + nx, lat2 + ny],
          [lon2 - nx, lat2 - ny], [lon1 - nx, lat1 - ny],
          [lon1 + nx, lat1 + ny],
        ]],
      },
      properties: props,
    });
  }
  return quads;
}

// GeoJSON for every stored fence (circle → ring, polygon → vertices), plus the
// wall-ribbon quads the 3D extrusion layer renders.
function fencesToGeoJson(fences) {
  const features = [];
  for (const f of fences || []) {
    let ring = null;
    let sizeM = 0; // wall height scales with the fence's footprint
    if (f.shape === 'polygon' && Array.isArray(f.vertices) && f.vertices.length >= 3) {
      ring = f.vertices.map(([lat, lon]) => [lon, lat]);
      ring.push(ring[0]); // close
      const lats = f.vertices.map((v) => v[0]);
      const lons = f.vertices.map((v) => v[1]);
      sizeM = haversineM(Math.min(...lats), Math.min(...lons), Math.max(...lats), Math.max(...lons)) / 2;
    } else if (f.radiusMeters > 0) {
      ring = circleRing(f.centerLat, f.centerLon, f.radiusMeters);
      sizeM = f.radiusMeters;
    }
    if (!ring) continue;
    const active = f.active !== false;
    features.push({
      type: 'Feature',
      geometry: { type: 'Polygon', coordinates: [ring] },
      // id rides along so TakMap's contextmenu hit-test can act on the fence.
      properties: { id: f.id, name: f.name || '', active },
    });
    // Floating 3D wall: top scales with fence size, base hovers just above the
    // ground so the ribbon reads as an aerial boundary when the view is tilted.
    const wallTop = Math.min(1200, Math.max(250, sizeM * 0.12));
    features.push(...wallQuads(ring, {
      id: f.id, name: f.name || '', active,
      kind: 'wall', wallBase: Math.round(wallTop * 0.15), wallTop: Math.round(wallTop),
    }));
  }
  return { type: 'FeatureCollection', features };
}

function emptyFc() {
  return { type: 'FeatureCollection', features: [] };
}

// Two-tone WebAudio chirp for zone alerts — no asset, works offline. Rising
// pair for an entry, falling for an exit. Silently a no-op until the browser
// has had a user gesture (the popup still shows).
let zoneAudioCtx;
function zoneBeep(entering) {
  try {
    zoneAudioCtx ??= new (window.AudioContext || window.webkitAudioContext)();
    const t0 = zoneAudioCtx.currentTime;
    (entering ? [660, 880] : [880, 660]).forEach((freq, i) => {
      const osc = zoneAudioCtx.createOscillator();
      const gain = zoneAudioCtx.createGain();
      osc.type = 'square';
      osc.frequency.value = freq;
      gain.gain.setValueAtTime(0.0001, t0 + i * 0.18);
      gain.gain.exponentialRampToValueAtTime(0.1, t0 + i * 0.18 + 0.02);
      gain.gain.exponentialRampToValueAtTime(0.0001, t0 + i * 0.18 + 0.16);
      osc.connect(gain).connect(zoneAudioCtx.destination);
      osc.start(t0 + i * 0.18);
      osc.stop(t0 + i * 0.18 + 0.17);
    });
  } catch {
    /* audio unavailable — visual popup carries the alert */
  }
}

/**
 * A fence's map extent as [[w,s],[e,n]] (circle → centre ± radius, polygon →
 * vertex bbox), or null when the record has no usable geometry. Exported for
 * the roster's go-to, which fits this instead of centering at a fixed zoom.
 */
export function fenceBounds(f) {
  if (f?.shape === 'polygon' && Array.isArray(f.vertices) && f.vertices.length) {
    const lats = f.vertices.map((v) => v[0]);
    const lons = f.vertices.map((v) => v[1]);
    return [[Math.min(...lons), Math.min(...lats)], [Math.max(...lons), Math.max(...lats)]];
  }
  if (Number.isFinite(f?.centerLat) && Number.isFinite(f?.centerLon) && f.radiusMeters > 0) {
    const latPad = f.radiusMeters / 111320;
    const lonPad = f.radiusMeters / (111320 * Math.max(0.2, Math.cos((f.centerLat * Math.PI) / 180)));
    return [
      [f.centerLon - lonPad, f.centerLat - latPad],
      [f.centerLon + lonPad, f.centerLat + latPad],
    ];
  }
  return null;
}

// Stroke presets for drawn shapes (sent as #RRGGBB; the server applies ATAK's
// standard alpha for the fill).
const SHAPE_COLORS = [
  ['#00928F', 'Teal'],
  ['#EF4444', 'Red'],
  ['#F59E0B', 'Yellow'],
  ['#3B82F6', 'Blue'],
  ['#22C55E', 'Green'],
  ['#FFFFFF', 'White'],
];

const BLANK_CASEVAC = {
  title: '',
  urgency: 'priority',
  ambulatory: false,
  litter: false,
  hoist: false,
  hlz_marking: '',
  friendlies: '',
  freq: '',
};

const truthyFlag = (v) => v === true || String(v).toLowerCase() === 'true';

// 9-line keys this form owns; anything else in the stored medevac map is
// carried over untouched when a casevac is edited (replaced).
const CASEVAC_FORM_KEYS = [
  'urgent', 'priority', 'routine', 'ambulatory', 'litter', 'hoist',
  'hlz_marking', 'friendlies', 'freq',
];

/** Form state prefilled from a stored casevac record (title + medevac map). */
export function casevacFormFrom(c) {
  const m = c?.medevac || {};
  const urg = casevacUrgency(m).key;
  return {
    title: c?.title || '',
    urgency: urg === 'unknown' ? 'priority' : urg,
    ambulatory: truthyFlag(m.ambulatory),
    litter: truthyFlag(m.litter),
    hoist: truthyFlag(m.hoist),
    hlz_marking: m.hlz_marking != null ? String(m.hlz_marking) : '',
    friendlies: m.friendlies != null ? String(m.friendlies) : '',
    freq: m.freq != null ? String(m.freq) : '',
  };
}

/** The 9-line fields map for the API: form values over any unmanaged extras. */
function casevacFieldsFrom(form, existingMedevac) {
  const fields = {};
  for (const [k, v] of Object.entries(existingMedevac || {})) {
    if (!CASEVAC_FORM_KEYS.includes(k) && v != null && v !== '') fields[k] = String(v);
  }
  fields[form.urgency] = 'true';
  if (form.ambulatory) fields.ambulatory = 'true';
  if (form.litter) fields.litter = 'true';
  if (form.hoist) fields.hoist = 'true';
  if (form.hlz_marking.trim()) fields.hlz_marking = form.hlz_marking.trim();
  if (form.friendlies.trim()) fields.friendlies = form.friendlies.trim();
  if (form.freq.trim()) fields.freq = form.freq.trim();
  return fields;
}

/** The shared 9-line inputs (title, urgency, modes, HLZ, friendlies, freq). */
function CasevacFields({ value, onChange }) {
  const set = (patch) => onChange({ ...value, ...patch });
  return (
    <>
      <label className="field">
        <span className="field__label">Title</span>
        <input className="field__input" autoFocus value={value.title}
          onChange={(ev) => set({ title: ev.target.value })} placeholder="CASEVAC Alpha" />
      </label>
      <label className="field">
        <span className="field__label">Urgency</span>
        <select className="field__select" value={value.urgency}
          onChange={(ev) => set({ urgency: ev.target.value })}>
          <option value="urgent">Urgent</option>
          <option value="priority">Priority</option>
          <option value="routine">Routine</option>
        </select>
      </label>
      <div style={{ display: 'flex', gap: 14, margin: '2px 0 6px', flexWrap: 'wrap' }}>
        {['ambulatory', 'litter', 'hoist'].map((k) => (
          <label key={k} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, textTransform: 'capitalize' }}>
            <input type="checkbox" checked={value[k]} onChange={() => set({ [k]: !value[k] })} />
            {k}
          </label>
        ))}
      </div>
      <label className="field">
        <span className="field__label">HLZ marking</span>
        <input className="field__input" value={value.hlz_marking}
          onChange={(ev) => set({ hlz_marking: ev.target.value })} placeholder="Red smoke" />
      </label>
      <label className="field">
        <span className="field__label">Friendlies</span>
        <input className="field__input" value={value.friendlies}
          onChange={(ev) => set({ friendlies: ev.target.value })} placeholder="4 PAX" />
      </label>
      <label className="field">
        <span className="field__label">Frequency / callsign</span>
        <input className="field__input" value={value.freq}
          onChange={(ev) => set({ freq: ev.target.value })} placeholder="31.55 / FH-1" />
      </label>
    </>
  );
}

/**
 * Inline CasEvac edit. The server has no casevac update endpoint and generates
 * a fresh uid on create, so "edit" is a REPLACE flow: raise a new casevac at
 * the record's same lat/lon with the updated 9-line, and delete the old uid
 * ONLY after the create succeeded — a failed save never loses the report.
 * onReplaced(oldUid) lets each host delete + refresh its own list/state.
 */
export function CasevacEditForm({ casevac, onReplaced, onClose }) {
  const [form, setForm] = useState(() => casevacFormFrom(casevac));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState(null);

  const submit = async (e) => {
    e.preventDefault();
    if (!form.title.trim() || saving) return;
    setSaving(true);
    setError(null);
    const res = await createCasevac({
      title: form.title.trim(),
      lat: casevac.lat,
      lon: casevac.lon,
      fields: casevacFieldsFrom(form, casevac.medevac),
    });
    setSaving(false);
    if (res.ok) {
      await onReplaced?.(casevac.uid); // delete the old record (create succeeded)
      onClose?.();
    } else {
      setError(res.body?.error || 'Save failed.');
    }
  };

  return (
    <form className="form" onSubmit={submit}
      style={{ margin: '6px 0 2px', padding: 8, border: '1px solid var(--line, #26303a)', borderRadius: 8 }}>
      <CasevacFields value={form} onChange={setForm} />
      {error && <div style={{ color: '#ef4444', fontSize: 12 }}>{error}</div>}
      <div className="form-actions">
        <button className="btn btn--sm" type="submit" disabled={saving || !form.title.trim()}>
          {saving ? 'Saving…' : 'Save'}
        </button>
        <button className="btn btn--ghost btn--sm" type="button" onClick={onClose}>Cancel</button>
      </div>
    </form>
  );
}

export default function MapDrawTools({ map }) {
  const settings = useSettings(); // live Map-Settings values (label size)
  const [mode, setMode] = useState(null); // null | 'geofence' | 'casevac' | 'polygon' | 'line' | 'circle'
  const [fences, setFences] = useState([]);
  const fencesRef = useRef([]);
  fencesRef.current = fences;

  // Geofence draw state: centre picked, live radius (m), and the confirm form.
  const [fenceCenter, setFenceCenter] = useState(null); // { lat, lon }
  const [fenceRadius, setFenceRadius] = useState(0);
  const [fenceForm, setFenceForm] = useState(null); // { lat, lon, radius, name, trigger } | null

  // CasEvac form opened at a clicked point.
  const [casevacAt, setCasevacAt] = useState(null); // { lat, lon } | null
  const [casevacForm, setCasevacForm] = useState(BLANK_CASEVAC);

  // Create-at-location from the map's right-click menu (TakMap dispatches a
  // window event so the menu stays decoupled from this component's forms):
  // casevac → open the 9-line at that point; geofence → open the fence confirm
  // form centred there with an editable default radius; rectangle/ellipse →
  // seed the first point (corner / centre) there and arm the draw mode so the
  // remaining clicks size the shape.
  useEffect(() => {
    const onCreateAt = (ev) => {
      const { kind, lat, lon } = ev.detail || {};
      if (!Number.isFinite(lat) || !Number.isFinite(lon)) return;
      if (kind === 'casevac') {
        setMode(null);
        setCasevacAt({ lat, lon });
        setCasevacForm(BLANK_CASEVAC);
      } else if (kind === 'geofence') {
        setMode(null);
        setFenceCenter({ lat, lon });
        setFenceRadius(500);
        setFenceForm({ lat, lon, radius: 500, name: '', trigger: 'both' });
      } else if (kind === 'rectangle') {
        setMode('rectangle');
        setRectCorner({ lat, lon });
        setRectDrag(null);
      } else if (kind === 'ellipse') {
        setMode('ellipse');
        setEllipseDraft({ lat, lon });
        setEllipseDrag(null);
      }
    };
    window.addEventListener('fttak:create-at', onCreateAt);
    return () => window.removeEventListener('fttak:create-at', onCreateAt);
  }, []);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);

  // List panels: stored geofences (fly-to / edit / toggle / delete) and
  // active casevacs (fly-to / view the 9-line / delete).
  const [panel, setPanel] = useState(null); // null | 'fences' | 'casevacs'
  const [fenceEdit, setFenceEdit] = useState(null); // { id, name, radius, trigger } | null
  const [casevacs, setCasevacs] = useState(null); // null until the panel loads
  const [casevacView, setCasevacView] = useState(null); // uid with the 9-line open
  const [casevacEdit, setCasevacEdit] = useState(null); // uid with the edit form open
  const [cevSend, setCevSend] = useState(null); // { uid, ok } transient rebroadcast feedback

  // Re-broadcast a stored CasEvac to every TAK client (same POST the marker
  // rows use — the server re-issues the stored CoT with fresh time/stale).
  const broadcastCasevac = async (c) => {
    const res = await sendCot(c.uid, null);
    setCevSend({ uid: c.uid, ok: res.ok });
    setTimeout(() => setCevSend((v) => (v && v.uid === c.uid ? null : v)), 1500);
  };

  // Shape draw state: clicked vertices (polygon/line), circle centre+radius,
  // and the confirm form ({ kind, points?|lat/lon/radius?|major/minor/angle?,
  // name, color }).
  const [shapePts, setShapePts] = useState([]);
  const [shapeCenter, setShapeCenter] = useState(null); // { lat, lon }
  const [shapeRadius, setShapeRadius] = useState(0);
  const [shapeForm, setShapeForm] = useState(null);

  // Rectangle draw: first corner, then the live/chosen opposite corner.
  const [rectCorner, setRectCorner] = useState(null); // { lat, lon }
  const [rectDrag, setRectDrag] = useState(null); // { lat, lon } | null

  // Ellipse draw, staged like the geofence flow: click the centre, move+click
  // to set the major semi-axis AND its heading (bearing centre→click), then
  // move+click again for the minor semi-axis. The draft keeps the preview
  // alive while the confirm form is open (form edits write back into it).
  const [ellipseDraft, setEllipseDraft] = useState(null); // { lat, lon, major?, angle?, minor? }
  const [ellipseDrag, setEllipseDrag] = useState(null); // live cursor { lat, lon }

  // ⬢-panel overlay diagnostic: live ground truth straight from the map —
  // does the fill layer exist, how many features does the source hold, how
  // many actually rendered in the current view. "layer ✗" or a 0 feature
  // count means the overlay is broken; "0 in view" with N features just
  // means the fences are outside the viewport. Ends the guessing when
  // someone reports "fences don't render".
  const [overlayDiag, setOverlayDiag] = useState(null);
  useEffect(() => {
    if (panel !== 'fences' || !map) {
      setOverlayDiag(null);
      return undefined;
    }
    const probe = () => {
      try {
        const hasLayer = !!map.getLayer(`${FENCE_SRC}-fill`);
        const count = map.getSource(FENCE_SRC)?._data?.features?.length ?? 0;
        let drawn = 0;
        if (hasLayer) {
          try {
            const ids = new Set(
              map.queryRenderedFeatures({ layers: [`${FENCE_SRC}-fill`] }).map((f) => f.properties?.id),
            );
            drawn = ids.size;
          } catch { drawn = 0; }
        }
        setOverlayDiag({ hasLayer, count, drawn });
      } catch {
        setOverlayDiag(null);
      }
    };
    probe();
    const t = setInterval(probe, 2000);
    return () => clearInterval(t);
  }, [panel, map, fences]);

  const modeRef = useRef(mode);
  modeRef.current = mode;
  const centerRef = useRef(fenceCenter);
  centerRef.current = fenceCenter;
  const shapePtsRef = useRef(shapePts);
  shapePtsRef.current = shapePts;
  const shapeCenterRef = useRef(shapeCenter);
  shapeCenterRef.current = shapeCenter;
  const rectCornerRef = useRef(rectCorner);
  rectCornerRef.current = rectCorner;
  const ellipseDraftRef = useRef(ellipseDraft);
  ellipseDraftRef.current = ellipseDraft;

  // Keep the stored-fence overlay fresh.
  const loadFences = async () => {
    const list = await getGeofences();
    if (Array.isArray(list)) setFences(list);
  };

  // Zone-alert opt-ins (fence ids) + the popup stack; everyone starts opted out.
  const [notifyIds, setNotifyIds] = useState(() => new Set());
  const notifyIdsRef = useRef(notifyIds);
  notifyIdsRef.current = notifyIds;
  const [zonePops, setZonePops] = useState([]);
  const [sentFence, setSentFence] = useState(null); // transient ✓ on the send button

  useEffect(() => {
    loadFences();
    getZoneNotifies().then((ids) => { if (Array.isArray(ids)) setNotifyIds(new Set(ids)); });
    const t = setInterval(loadFences, 30000);
    // Fence mutations elsewhere (map context menu, roster rows) announce
    // themselves here so the overlay updates without waiting for the poll.
    window.addEventListener('fttak:geofences-changed', loadFences);
    return () => {
      clearInterval(t);
      window.removeEventListener('fttak:geofences-changed', loadFences);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Subscribed zone alerts: live geofence enter/exit events (re-announced on
  // window by App) matched against opted-in fences by the title's fence name —
  // sound + popup, auto-dismissed. Opt-in only; no subscriptions = silence.
  useEffect(() => {
    const onEvt = (ev) => {
      const e = ev.detail;
      if (!e || (e.kind !== 'geofence-enter' && e.kind !== 'geofence-exit')) return;
      const subs = notifyIdsRef.current;
      if (!subs.size || typeof e.title !== 'string') return;
      const fence = (fencesRef.current || []).find(
        (f) => subs.has(f.id) && e.title.endsWith(`geofence ${f.name}`));
      if (!fence) return;
      zoneBeep(e.kind === 'geofence-enter');
      const popId = String(e.id || Math.random());
      setZonePops((prev) => [...prev.slice(-3), { id: popId, title: e.title, kind: e.kind }]);
      setTimeout(() => setZonePops((prev) => prev.filter((p) => p.id !== popId)), 8000);
    };
    window.addEventListener('fttak:cot-event', onEvt);
    return () => window.removeEventListener('fttak:cot-event', onEvt);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const toggleNotify = async (f) => {
    const on = !notifyIds.has(f.id);
    await setZoneNotify(f.id, on);
    setNotifyIds((prev) => {
      const next = new Set(prev);
      if (on) next.add(f.id); else next.delete(f.id);
      return next;
    });
  };

  const sendFenceToAtak = async (f) => {
    await broadcastGeofence(f.id);
    setSentFence(f.id);
    setTimeout(() => setSentFence((cur) => (cur === f.id ? null : cur)), 1800);
  };

  // --- map overlay (sources + layers), resilient to style reloads ------------
  useEffect(() => {
    if (!map) return undefined;

    // addSource/addLayer THROW while a style is (re)loading ("Style is not
    // done loading"): TakMap hands the map to this component right after
    // construction, but MapLibre defers the style load to the next animation
    // frame — so the first ensure() can run against a not-yet-loaded style.
    // Unguarded, that throw aborted this effect BEFORE the styledata listener
    // was registered, so the fence overlay never existed for the whole
    // session (fence data kept loading fine — the roster listed fences while
    // the map showed nothing). Guard every style mutation and retry on the
    // next 'idle', when the style is guaranteed settled.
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
        const refill = !map.getSource(FENCE_SRC); // style swap wiped our sources
        if (!map.getSource(FENCE_SRC)) {
          map.addSource(FENCE_SRC, { type: 'geojson', data: emptyFc() });
          const notWall = ['!=', ['get', 'kind'], 'wall'];
          map.addLayer({
            id: `${FENCE_SRC}-fill`, type: 'fill', source: FENCE_SRC, filter: notWall,
            paint: {
              'fill-color': ['case', ['get', 'active'], '#f59e0b', '#64748b'],
              // 12%: perceptible over satellite imagery (8% washed out against
              // it) while still letting the basemap read through.
              'fill-opacity': 0.12,
            },
          });
          map.addLayer({
            id: `${FENCE_SRC}-line`, type: 'line', source: FENCE_SRC, filter: notWall,
            paint: {
              'line-color': ['case', ['get', 'active'], '#f59e0b', '#64748b'],
              'line-width': 2, 'line-dasharray': [2, 1.5], 'line-opacity': 0.9,
            },
          });
          // The 3D boundary wall: extruded ribbon quads hovering just above
          // the ground (per-feature wallBase/wallTop). Invisible edge-on in 2D;
          // tilting the camera reveals it.
          map.addLayer({
            id: `${FENCE_SRC}-wall`, type: 'fill-extrusion', source: FENCE_SRC,
            filter: ['==', ['get', 'kind'], 'wall'],
            paint: {
              'fill-extrusion-color': ['case', ['get', 'active'], '#f59e0b', '#64748b'],
              'fill-extrusion-base': ['get', 'wallBase'],
              'fill-extrusion-height': ['get', 'wallTop'],
              'fill-extrusion-opacity': 0.5,
            },
          });
          map.addLayer({
            id: `${FENCE_SRC}-label`, type: 'symbol', source: FENCE_SRC, filter: notWall,
            layout: {
              'text-field': ['get', 'name'], 'text-size': 12 * labelSizeFactor(),
              'symbol-placement': 'line', 'text-offset': [0, -0.6],
              // Must name the self-hosted font: MapLibre's default stack
              // (Open Sans/Arial Unicode) isn't in /font, the SPA fallback
              // answers the glyph fetch with index.html, the pbf parse throws
              // ("Unimplemented type: 4", swallowed by the map error handler)
              // and the errored tile takes the fill+line layers down with it —
              // fences never render at all.
              'text-font': ['Noto Sans Regular'],
            },
            paint: { 'text-color': '#f59e0b', 'text-halo-color': '#0b1016', 'text-halo-width': 1.2 },
          });
        }
        if (!map.getSource(PREVIEW_SRC)) {
          map.addSource(PREVIEW_SRC, { type: 'geojson', data: emptyFc() });
          map.addLayer({
            id: `${PREVIEW_SRC}-fill`, type: 'fill', source: PREVIEW_SRC,
            paint: { 'fill-color': '#35c3b0', 'fill-opacity': 0.12 },
          });
          map.addLayer({
            id: `${PREVIEW_SRC}-line`, type: 'line', source: PREVIEW_SRC,
            paint: { 'line-color': '#35c3b0', 'line-width': 2 },
          });
        }

        // Ordering: opaque raster layers added AFTER us (server overlays,
        // offline MBTiles, extra basemaps) would paint over the fences. If any
        // raster now sits above the fence fill, move the overlay layers back
        // to the top. Conditional on purpose: moveLayer fires 'styledata'
        // (which re-runs ensure), so an unconditional move would loop.
        const layers = map.getStyle()?.layers || [];
        const fillIdx = layers.findIndex((l) => l.id === `${FENCE_SRC}-fill`);
        const topRasterIdx = layers.reduce((acc, l, i) => (l.type === 'raster' ? i : acc), -1);
        if (fillIdx !== -1 && topRasterIdx > fillIdx) {
          for (const id of [
            `${FENCE_SRC}-fill`, `${FENCE_SRC}-wall`, `${FENCE_SRC}-line`, `${FENCE_SRC}-label`,
            `${PREVIEW_SRC}-fill`, `${PREVIEW_SRC}-line`,
          ]) {
            if (map.getLayer(id)) map.moveLayer(id); // no beforeId → top
          }
        }

        // A style swap recreated the sources EMPTY — re-push the current fences
        // immediately instead of waiting for the next 30s poll (fences appeared
        // to vanish after adding one + any basemap change).
        if (refill) {
          const src = map.getSource(FENCE_SRC);
          if (src) src.setData(fencesToGeoJson(fencesRef.current));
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

  // Push stored fences into the overlay when they change.
  useEffect(() => {
    const src = map && map.getSource(FENCE_SRC);
    if (src) src.setData(fencesToGeoJson(fences));
  }, [map, fences]);

  // Label size (Map settings) — rescale the fence name labels live. 100% is
  // the stock 12px; ensure() applies the same factor at layer creation.
  useEffect(() => {
    if (map?.getLayer(`${FENCE_SRC}-label`)) {
      map.setLayoutProperty(`${FENCE_SRC}-label`, 'text-size', 12 * labelSizeFactor());
    }
  }, [map, settings.labelSize]);

  // Live preview while drawing: geofence/shape circle, or the clicked
  // polygon/line vertices so far.
  useEffect(() => {
    const src = map && map.getSource(PREVIEW_SRC);
    if (!src) return;
    const features = [];
    if (fenceCenter && fenceRadius > 0) {
      features.push({
        type: 'Feature',
        geometry: { type: 'Polygon', coordinates: [circleRing(fenceCenter.lat, fenceCenter.lon, fenceRadius)] },
        properties: {},
      });
    }
    if (shapeCenter && shapeRadius > 0) {
      features.push({
        type: 'Feature',
        geometry: { type: 'Polygon', coordinates: [circleRing(shapeCenter.lat, shapeCenter.lon, shapeRadius)] },
        properties: {},
      });
    }
    if (shapePts.length >= 2) {
      const path = shapePts.map((p) => [p.lon, p.lat]);
      features.push({ type: 'Feature', geometry: { type: 'LineString', coordinates: path }, properties: {} });
      if (mode === 'polygon' && shapePts.length >= 3) {
        features.push({
          type: 'Feature',
          geometry: { type: 'Polygon', coordinates: [[...path, path[0]]] },
          properties: {},
        });
      }
    }
    if (rectCorner && rectDrag) {
      features.push({
        type: 'Feature',
        geometry: { type: 'Polygon', coordinates: [cornersToRing(rectCornersFrom(rectCorner, rectDrag))] },
        properties: {},
      });
    }
    if (ellipseDraft) {
      const d = ellipseDraft;
      const drag = ellipseDrag;
      const dragDist = drag ? Math.max(5, Math.round(haversineM(d.lat, d.lon, drag.lat, drag.lon))) : 0;
      let major = d.major;
      let angle = d.angle || 0;
      let minor = d.minor;
      if (major == null && drag) {
        // Stage 1: the cursor drags out the major axis (shown as a circle).
        major = dragDist;
        angle = bearingDeg(d.lat, d.lon, drag.lat, drag.lon);
        minor = dragDist;
      } else if (major != null && minor == null) {
        // Stage 2: the cursor drags out the minor semi-axis.
        minor = drag ? dragDist : Math.round(major / 2);
      }
      if (major > 0 && minor > 0) {
        features.push({
          type: 'Feature',
          geometry: { type: 'Polygon', coordinates: [ellipseRing(d.lat, d.lon, major, minor, angle)] },
          properties: {},
        });
      }
    }
    src.setData(features.length ? { type: 'FeatureCollection', features } : emptyFc());
  }, [map, fenceCenter, fenceRadius, shapeCenter, shapeRadius, shapePts, mode, rectCorner, rectDrag, ellipseDraft, ellipseDrag]);

  // --- map interaction -------------------------------------------------------
  useEffect(() => {
    if (!map) return undefined;

    const onClick = (e) => {
      const m = modeRef.current;
      if (m === 'casevac') {
        setCasevacAt({ lat: e.lngLat.lat, lon: e.lngLat.lng });
        setCasevacForm(BLANK_CASEVAC);
        setMode(null);
        return;
      }
      if (m === 'geofence') {
        if (!centerRef.current) {
          // First click sets the centre; move to size it, click again to fix.
          setFenceCenter({ lat: e.lngLat.lat, lon: e.lngLat.lng });
          setFenceRadius(0);
        } else {
          const c = centerRef.current;
          const r = Math.max(10, Math.round(haversineM(c.lat, c.lon, e.lngLat.lat, e.lngLat.lng)));
          setFenceForm({ lat: c.lat, lon: c.lon, radius: r, name: '', trigger: 'both' });
          setFenceRadius(r);
          setMode(null);
        }
        return;
      }
      if (m === 'polygon' || m === 'line') {
        setShapePts((prev) => [...prev, { lat: e.lngLat.lat, lon: e.lngLat.lng }]);
        return;
      }
      if (m === 'circle') {
        if (!shapeCenterRef.current) {
          setShapeCenter({ lat: e.lngLat.lat, lon: e.lngLat.lng });
          setShapeRadius(0);
        } else {
          const c = shapeCenterRef.current;
          const r = Math.max(5, Math.round(haversineM(c.lat, c.lon, e.lngLat.lat, e.lngLat.lng)));
          setShapeRadius(r);
          setShapeForm({ kind: 'circle', lat: c.lat, lon: c.lon, radius: r, name: '', color: SHAPE_COLORS[0][0] });
          setMode(null);
        }
        return;
      }
      if (m === 'rectangle') {
        if (!rectCornerRef.current) {
          // First click fixes one corner; move to size, click the opposite one.
          setRectCorner({ lat: e.lngLat.lat, lon: e.lngLat.lng });
          setRectDrag(null);
        } else {
          const a = rectCornerRef.current;
          const b = { lat: e.lngLat.lat, lon: e.lngLat.lng };
          setRectDrag(b); // keeps the preview up while the form is open
          setShapeForm({ kind: 'rectangle', points: rectCornersFrom(a, b), name: '', color: SHAPE_COLORS[0][0] });
          setMode(null);
        }
        return;
      }
      if (m === 'ellipse') {
        const d = ellipseDraftRef.current;
        const p = { lat: e.lngLat.lat, lon: e.lngLat.lng };
        if (!d) {
          setEllipseDraft({ lat: p.lat, lon: p.lon });
        } else if (d.major == null) {
          // Second click: major semi-axis length + the axis heading.
          const major = Math.max(5, Math.round(haversineM(d.lat, d.lon, p.lat, p.lon)));
          setEllipseDraft({ ...d, major, angle: Math.round(bearingDeg(d.lat, d.lon, p.lat, p.lon)) });
        } else {
          // Third click: minor semi-axis; open the confirm form.
          const minor = Math.max(5, Math.round(haversineM(d.lat, d.lon, p.lat, p.lon)));
          setEllipseDraft({ ...d, minor });
          setShapeForm({
            kind: 'ellipse', lat: d.lat, lon: d.lon,
            major: d.major, minor, angle: d.angle || 0,
            name: '', color: SHAPE_COLORS[0][0],
          });
          setMode(null);
        }
      }
    };

    const onMove = (e) => {
      if (modeRef.current === 'geofence' && centerRef.current) {
        const c = centerRef.current;
        setFenceRadius(Math.round(haversineM(c.lat, c.lon, e.lngLat.lat, e.lngLat.lng)));
      }
      if (modeRef.current === 'circle' && shapeCenterRef.current) {
        const c = shapeCenterRef.current;
        setShapeRadius(Math.round(haversineM(c.lat, c.lon, e.lngLat.lat, e.lngLat.lng)));
      }
      if (modeRef.current === 'rectangle' && rectCornerRef.current) {
        setRectDrag({ lat: e.lngLat.lat, lon: e.lngLat.lng });
      }
      if (modeRef.current === 'ellipse' && ellipseDraftRef.current) {
        setEllipseDrag({ lat: e.lngLat.lat, lon: e.lngLat.lng });
      }
    };

    // Double-click finishes a polygon/line (the last dblclick also fired a
    // regular click that added its point — drop that duplicate).
    const onDblClick = (e) => {
      const m = modeRef.current;
      if (m !== 'polygon' && m !== 'line') return;
      e.preventDefault();
      const pts = shapePtsRef.current.slice(0, -1);
      const minimum = m === 'polygon' ? 3 : 2;
      if (pts.length < minimum) return;
      setShapePts(pts);
      setShapeForm({ kind: m, points: pts, name: '', color: SHAPE_COLORS[0][0] });
      setMode(null);
    };

    map.on('click', onClick);
    map.on('mousemove', onMove);
    map.on('dblclick', onDblClick);
    return () => {
      map.off('click', onClick);
      map.off('mousemove', onMove);
      map.off('dblclick', onDblClick);
    };
  }, [map]);

  // Vertex modes own double-click (finish), so suspend the map's dblclick zoom.
  useEffect(() => {
    if (!map) return undefined;
    if (mode === 'polygon' || mode === 'line') {
      map.doubleClickZoom.disable();
      return () => map.doubleClickZoom.enable();
    }
    return undefined;
  }, [map, mode]);

  // Enter finishes a polygon/line without the dblclick double-point; Escape
  // cancels whatever draw is armed.
  useEffect(() => {
    const onKey = (e) => {
      const m = modeRef.current;
      if (e.key === 'Enter' && (m === 'polygon' || m === 'line')) {
        const pts = shapePtsRef.current;
        const minimum = m === 'polygon' ? 3 : 2;
        if (pts.length >= minimum) {
          setShapeForm({ kind: m, points: pts, name: '', color: SHAPE_COLORS[0][0] });
          setMode(null);
        }
      }
      if (e.key === 'Escape' && m) {
        setMode(null);
        setShapePts([]);
        setShapeCenter(null);
        setShapeRadius(0);
        setFenceCenter(null);
        setFenceRadius(0);
        setRectCorner(null);
        setRectDrag(null);
        setEllipseDraft(null);
        setEllipseDrag(null);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  // Crosshair cursor while a draw mode is armed.
  useEffect(() => {
    if (!map) return undefined;
    const canvas = map.getCanvas();
    const prev = canvas.style.cursor;
    canvas.style.cursor = mode ? 'crosshair' : prev;
    return () => { canvas.style.cursor = prev; };
  }, [map, mode]);

  const resetDrafts = () => {
    setFenceCenter(null);
    setFenceRadius(0);
    setFenceForm(null);
    setCasevacAt(null);
    setShapePts([]);
    setShapeCenter(null);
    setShapeRadius(0);
    setShapeForm(null);
    setRectCorner(null);
    setRectDrag(null);
    setEllipseDraft(null);
    setEllipseDrag(null);
    setFeedback(null);
  };

  const arm = (which) => {
    setMode((m) => (m === which ? null : which));
    resetDrafts();
    setPanel(null);
    setFenceEdit(null);
  };

  const togglePanel = (which) => {
    // Opening a list panel cancels any armed draw mode and open draft form.
    // The draft DrawPanels render at the same anchor as the list panels, so a
    // form left open (or completed by a map click while the list was up)
    // stacked on top of the panel and blocked its go-to/edit/cancel buttons.
    setMode(null);
    resetDrafts();
    setPanel((p) => (p === which ? null : which));
    setFenceEdit(null);
    setCasevacView(null);
    setCasevacEdit(null);
  };

  const flyTo = (lat, lon) => {
    if (!map || !Number.isFinite(lat) || !Number.isFinite(lon)) return;
    map.flyTo({ center: [lon, lat], zoom: Math.max(map.getZoom(), 13), duration: 900 });
  };

  // Where to fly for a fence: its centre, or the first polygon vertex.
  const fencePos = (f) =>
    f.shape === 'polygon' && Array.isArray(f.vertices) && f.vertices.length
      ? { lat: f.vertices[0][0], lon: f.vertices[0][1] }
      : { lat: f.centerLat, lon: f.centerLon };

  // Go-to for a fence FITS its extent instead of centering at a fixed zoom:
  // centering a multi-km circle at z13+ puts the entire ring outside the
  // viewport — "the fence doesn't render" when it's simply off-screen.
  const flyToFence = (f) => {
    if (!map) return;
    const b = fenceBounds(f);
    if (b) map.fitBounds(b, { padding: 60, duration: 900, maxZoom: 16 });
    else { const p = fencePos(f); flyTo(p.lat, p.lon); }
  };

  const toggleFenceActive = async (f) => {
    await updateGeofence(f.id, { active: f.active === false });
    loadFences();
  };

  const removeFence = async (f) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Delete geofence ${f.name || f.id}?`)) return;
    await deleteGeofence(f.id);
    loadFences();
  };

  const saveFenceEdit = async (e) => {
    e.preventDefault();
    if (!fenceEdit) return;
    setBusy(true);
    const res = await updateGeofence(fenceEdit.id, {
      name: fenceEdit.name.trim() || undefined,
      radiusMeters: fenceEdit.radius > 0 ? fenceEdit.radius : undefined,
      trigger: fenceEdit.trigger,
    });
    setBusy(false);
    if (res.ok) {
      setFenceEdit(null);
      loadFences();
    }
  };

  // Casevac list: loaded while the panel is open, refreshed on a light poll.
  useEffect(() => {
    if (panel !== 'casevacs') return undefined;
    let alive = true;
    const load = async () => {
      const list = await getCasevacs();
      if (alive && Array.isArray(list)) setCasevacs(list);
    };
    load();
    const t = setInterval(load, 15000);
    return () => { alive = false; clearInterval(t); };
  }, [panel]);

  const removeCasevac = async (c) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Delete CasEvac ${c.title || c.callsign || c.uid}?`)) return;
    await deleteCasevac(c.uid);
    setCasevacs((prev) => (prev || []).filter((x) => x.uid !== c.uid));
  };

  const armGeofence = () => arm('geofence');
  const armCasevac = () => arm('casevac');

  const cancelFence = () => {
    setFenceForm(null);
    setFenceCenter(null);
    setFenceRadius(0);
  };

  const submitFence = async (e) => {
    e.preventDefault();
    if (!fenceForm) return;
    setBusy(true);
    setFeedback(null);
    const res = await createGeofence({
      name: fenceForm.name.trim() || 'Geofence',
      shape: 'circle',
      centerLat: fenceForm.lat,
      centerLon: fenceForm.lon,
      radiusMeters: fenceForm.radius,
      trigger: fenceForm.trigger,
      active: true,
    });
    setBusy(false);
    if (res.ok) {
      cancelFence();
      setFeedback({ ok: true, msg: 'Geofence created.' });
      loadFences();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || 'Create failed.' });
    }
  };

  const submitCasevac = async (e) => {
    e.preventDefault();
    if (!casevacAt || !casevacForm.title.trim()) return;
    setBusy(true);
    setFeedback(null);
    const fields = { [casevacForm.urgency]: 'true' };
    if (casevacForm.ambulatory) fields.ambulatory = 'true';
    if (casevacForm.litter) fields.litter = 'true';
    if (casevacForm.hoist) fields.hoist = 'true';
    if (casevacForm.hlz_marking.trim()) fields.hlz_marking = casevacForm.hlz_marking.trim();
    if (casevacForm.friendlies.trim()) fields.friendlies = casevacForm.friendlies.trim();
    if (casevacForm.freq.trim()) fields.freq = casevacForm.freq.trim();
    const res = await createCasevac({
      title: casevacForm.title.trim(),
      lat: casevacAt.lat,
      lon: casevacAt.lon,
      fields,
    });
    setBusy(false);
    if (res.ok) {
      setCasevacAt(null);
      setFeedback({ ok: true, msg: 'CasEvac raised.' });
    } else {
      setFeedback({ ok: false, msg: res.body?.error || 'Create failed.' });
    }
  };

  const submitShape = async (e) => {
    e.preventDefault();
    if (!shapeForm) return;
    setBusy(true);
    setFeedback(null);
    const defaultNames = { circle: 'Circle', line: 'Route', rectangle: 'Rectangle', ellipse: 'Ellipse' };
    const res = await createShape({
      kind: shapeForm.kind,
      name: shapeForm.name.trim() || defaultNames[shapeForm.kind] || 'Area',
      points: shapeForm.points,
      lat: shapeForm.lat,
      lon: shapeForm.lon,
      radiusMeters: shapeForm.radius,
      // Ellipse semi-axes (m) + major-axis heading (deg clockwise from north).
      majorMeters: shapeForm.major,
      minorMeters: shapeForm.minor,
      angleDegrees: shapeForm.angle,
      strokeColor: shapeForm.color,
      fillColor: shapeForm.color,
    });
    setBusy(false);
    if (res.ok) {
      resetDrafts();
      setFeedback({ ok: true, msg: 'Shape sent to all TAK clients.' });
    } else {
      setFeedback({ ok: false, msg: res.body?.error || 'Create failed.' });
    }
  };

  const cancelShape = () => {
    setShapeForm(null);
    setShapePts([]);
    setShapeCenter(null);
    setShapeRadius(0);
    setRectCorner(null);
    setRectDrag(null);
    setEllipseDraft(null);
    setEllipseDrag(null);
  };

  const hint =
    mode === 'geofence'
      ? (fenceCenter ? 'Move and click again to set the radius' : 'Click the map to set the fence centre')
      : mode === 'casevac'
        ? 'Click the map to drop the CasEvac'
        : mode === 'polygon'
          ? `Click the vertices (${shapePts.length} so far) · double-click or Enter to finish · Esc cancels`
          : mode === 'line'
            ? `Click the route points (${shapePts.length} so far) · double-click or Enter to finish · Esc cancels`
            : mode === 'circle'
              ? (shapeCenter ? 'Move and click again to set the radius' : 'Click the map to set the circle centre')
              : mode === 'rectangle'
                ? (rectCorner ? 'Move and click the opposite corner' : 'Click the map to set the first corner')
                : mode === 'ellipse'
                  ? (!ellipseDraft
                    ? 'Click the map to set the ellipse centre'
                    : ellipseDraft.major == null
                      ? 'Move and click to set the major axis (length + heading)'
                      : 'Move and click to set the minor axis')
                  : null;

  return (
    <>
      {zonePops.length > 0 && (
        <div style={{
          position: 'fixed', top: 64, left: '50%', transform: 'translateX(-50%)',
          zIndex: 80, display: 'grid', gap: 6, pointerEvents: 'none',
        }}>
          {zonePops.map((p) => (
            <div key={p.id} style={{
              background: '#1a1205', border: '1px solid #f59e0b', color: '#fbbf24',
              padding: '8px 14px', borderRadius: 8, fontSize: 13, fontWeight: 600,
              letterSpacing: '.02em', boxShadow: '0 4px 16px rgba(0,0,0,.55)',
            }}>
              ⚠ {p.title}
            </div>
          ))}
        </div>
      )}
      <button
        type="button"
        className={`map-rail__tool ${mode === 'geofence' ? 'map-rail__tool--active' : ''}`}
        onClick={armGeofence}
        title="Draw geofence (click centre, move, click to set radius)"
      >
        ⬡
      </button>
      <button
        type="button"
        className={`map-rail__tool ${panel === 'fences' ? 'map-rail__tool--active' : ''}`}
        onClick={() => togglePanel('fences')}
        title="Geofence list (fly to, edit, enable/disable, delete)"
      >
        ⬢
      </button>
      <button
        type="button"
        className={`map-rail__tool ${mode === 'casevac' ? 'map-rail__tool--active' : ''}`}
        onClick={armCasevac}
        title="Place CasEvac (click the map)"
      >
        ⛑
      </button>
      <button
        type="button"
        className={`map-rail__tool ${panel === 'casevacs' ? 'map-rail__tool--active' : ''}`}
        onClick={() => togglePanel('casevacs')}
        title="CasEvac list (fly to, view the 9-line, edit, delete)"
      >
        ⚑
      </button>
      <button
        type="button"
        className={`map-rail__tool ${mode === 'polygon' ? 'map-rail__tool--active' : ''}`}
        onClick={() => arm('polygon')}
        title="Draw area (click vertices, double-click to finish) — shared with all TAK clients"
      >
        ⬠
      </button>
      <button
        type="button"
        className={`map-rail__tool ${mode === 'line' ? 'map-rail__tool--active' : ''}`}
        onClick={() => arm('line')}
        title="Draw route/line (click points, double-click to finish) — shared with all TAK clients"
      >
        ╱
      </button>
      <button
        type="button"
        className={`map-rail__tool ${mode === 'circle' ? 'map-rail__tool--active' : ''}`}
        onClick={() => arm('circle')}
        title="Draw circle (click centre, move, click to set radius) — shared with all TAK clients"
      >
        ◯
      </button>
      <button
        type="button"
        className={`map-rail__tool ${mode === 'rectangle' ? 'map-rail__tool--active' : ''}`}
        onClick={() => arm('rectangle')}
        title="Draw rectangle (click a corner, move, click the opposite corner) — shared with all TAK clients"
      >
        ▭
      </button>
      <button
        type="button"
        className={`map-rail__tool ${mode === 'ellipse' ? 'map-rail__tool--active' : ''}`}
        onClick={() => arm('ellipse')}
        title="Draw ellipse (click centre, click to set the major axis + heading, click to set the minor axis) — shared with all TAK clients"
      >
        ⬭
      </button>

      {hint && <div className="map-rail__hint">{hint}</div>}
      {feedback && (
        <div className="map-rail__hint" style={{ color: feedback.ok ? '#35c3b0' : '#ef4444' }}>
          {feedback.msg}
        </div>
      )}

      {shapeForm && (
        <DrawPanel
          title={{
            circle: 'New circle', line: 'New route', rectangle: 'New rectangle', ellipse: 'New ellipse',
          }[shapeForm.kind] || 'New area'}
          onClose={cancelShape}
        >
          <form className="form" onSubmit={submitShape}>
            <label className="field">
              <span className="field__label">Name</span>
              <input
                className="field__input"
                autoFocus
                value={shapeForm.name}
                onChange={(ev) => setShapeForm({ ...shapeForm, name: ev.target.value })}
                placeholder={{
                  circle: 'e.g. Exclusion zone', line: 'e.g. Patrol route',
                  rectangle: 'e.g. Search box', ellipse: 'e.g. Coverage area',
                }[shapeForm.kind] || 'e.g. AO Bravo'}
              />
            </label>
            {shapeForm.kind === 'circle' && (
              <label className="field">
                <span className="field__label">Radius (m)</span>
                <input
                  className="field__input"
                  type="number"
                  min="5"
                  value={shapeForm.radius}
                  onChange={(ev) => {
                    const r = Math.max(5, Number(ev.target.value) || 0);
                    setShapeForm({ ...shapeForm, radius: r });
                    setShapeRadius(r);
                  }}
                />
              </label>
            )}
            {shapeForm.kind === 'ellipse' && (
              <>
                <label className="field">
                  <span className="field__label">Major semi-axis (m)</span>
                  <input
                    className="field__input"
                    type="number"
                    min="5"
                    value={shapeForm.major}
                    onChange={(ev) => {
                      const v = Math.max(5, Number(ev.target.value) || 0);
                      setShapeForm({ ...shapeForm, major: v });
                      setEllipseDraft((d) => (d ? { ...d, major: v } : d));
                    }}
                  />
                </label>
                <label className="field">
                  <span className="field__label">Minor semi-axis (m)</span>
                  <input
                    className="field__input"
                    type="number"
                    min="5"
                    value={shapeForm.minor}
                    onChange={(ev) => {
                      const v = Math.max(5, Number(ev.target.value) || 0);
                      setShapeForm({ ...shapeForm, minor: v });
                      setEllipseDraft((d) => (d ? { ...d, minor: v } : d));
                    }}
                  />
                </label>
                <label className="field">
                  <span className="field__label">Heading (°)</span>
                  <input
                    className="field__input"
                    type="number"
                    min="0"
                    max="359"
                    value={shapeForm.angle}
                    onChange={(ev) => {
                      const v = ((Number(ev.target.value) || 0) % 360 + 360) % 360;
                      setShapeForm({ ...shapeForm, angle: v });
                      setEllipseDraft((d) => (d ? { ...d, angle: v } : d));
                    }}
                  />
                </label>
              </>
            )}
            <label className="field">
              <span className="field__label">Colour</span>
              <select
                className="field__select"
                value={shapeForm.color}
                onChange={(ev) => setShapeForm({ ...shapeForm, color: ev.target.value })}
              >
                {SHAPE_COLORS.map(([value, labelText]) => (
                  <option key={value} value={value}>{labelText}</option>
                ))}
              </select>
            </label>
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy}>
                {busy ? 'Sending…' : 'Send to all clients'}
              </button>
              <button className="btn btn--ghost" type="button" onClick={cancelShape}>Cancel</button>
            </div>
          </form>
        </DrawPanel>
      )}

      {panel === 'fences' && (
        <DrawPanel
          title={`Geofences (${fences.length})`}
          onClose={() => { setPanel(null); setFenceEdit(null); }}
          width={320}
        >
          {overlayDiag && (
            <div style={{ fontSize: 11, opacity: 0.65, marginBottom: 8 }}>
              overlay: layer {overlayDiag.hasLayer ? '✓' : '✗'} · {overlayDiag.count} feature
              {overlayDiag.count === 1 ? '' : 's'} · {overlayDiag.drawn} in view
            </div>
          )}
          <div style={{ maxHeight: '55vh', overflowY: 'auto', display: 'grid', gap: 8 }}>
            {fences.length === 0 && (
              <div style={{ fontSize: 13, opacity: 0.7 }}>No geofences yet — draw one with the ⬡ tool.</div>
            )}
            {fences.map((f) => {
              const active = f.active !== false;
              return fenceEdit?.id === f.id ? (
                <form
                  key={f.id}
                  className="form"
                  onSubmit={saveFenceEdit}
                  style={{ border: '1px solid var(--line, #26303a)', borderRadius: 8, padding: 8 }}
                >
                  <label className="field">
                    <span className="field__label">Name</span>
                    <input className="field__input" autoFocus value={fenceEdit.name}
                      onChange={(ev) => setFenceEdit({ ...fenceEdit, name: ev.target.value })} />
                  </label>
                  {f.shape !== 'polygon' && (
                    <label className="field">
                      <span className="field__label">Radius (m)</span>
                      <input className="field__input" type="number" min="10" value={fenceEdit.radius}
                        onChange={(ev) =>
                          setFenceEdit({ ...fenceEdit, radius: Math.max(10, Number(ev.target.value) || 0) })} />
                    </label>
                  )}
                  <label className="field">
                    <span className="field__label">Trigger</span>
                    <select className="field__select" value={fenceEdit.trigger}
                      onChange={(ev) => setFenceEdit({ ...fenceEdit, trigger: ev.target.value })}>
                      <option value="both">Enter &amp; exit</option>
                      <option value="enter">Enter</option>
                      <option value="exit">Exit</option>
                    </select>
                  </label>
                  <div className="form-actions">
                    <button className="btn btn--sm" type="submit" disabled={busy}>{busy ? 'Saving…' : 'Save'}</button>
                    <button className="btn btn--ghost btn--sm" type="button" onClick={() => setFenceEdit(null)}>Cancel</button>
                  </div>
                </form>
              ) : (
                <div key={f.id} style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                  <div style={{ flex: 1, minWidth: 0 }}>
                    <div
                      style={{
                        fontSize: 13, fontWeight: 600, overflow: 'hidden', textOverflow: 'ellipsis',
                        whiteSpace: 'nowrap', color: active ? undefined : '#64748b',
                      }}
                    >
                      {f.name || 'Geofence'}
                    </div>
                    <div style={{ fontSize: 11, opacity: 0.7 }}>
                      {f.shape === 'polygon'
                        ? `polygon · ${(f.vertices || []).length} pts`
                        : `circle · ${Math.round(f.radiusMeters)} m`}
                      {' · '}{f.trigger}{active ? '' : ' · disabled'}
                    </div>
                  </div>
                  <button type="button" className="btn btn--ghost btn--sm" title="Go to on map"
                    onClick={() => flyToFence(f)}>⌖</button>
                  <button type="button" className="btn btn--ghost btn--sm"
                    title={notifyIds.has(f.id)
                      ? 'Zone alerts ON (sound + popup) — click to turn off'
                      : 'Notify me (sound + popup) when something enters/exits'}
                    style={notifyIds.has(f.id) ? { color: '#f59e0b' } : undefined}
                    onClick={() => toggleNotify(f)}>{notifyIds.has(f.id) ? '🔔' : '🔕'}</button>
                  <button type="button" className="btn btn--ghost btn--sm" title="Send to ATAK now"
                    onClick={() => sendFenceToAtak(f)}>{sentFence === f.id ? '✓' : '📡'}</button>
                  <button type="button" className="btn btn--ghost btn--sm" title="Edit name / radius / trigger"
                    onClick={() =>
                      setFenceEdit({ id: f.id, name: f.name || '', radius: Math.round(f.radiusMeters) || 0, trigger: f.trigger || 'both' })}>
                    ✎
                  </button>
                  <button type="button" className="btn btn--ghost btn--sm"
                    title={active ? 'Active — click to disable' : 'Disabled — click to enable'}
                    onClick={() => toggleFenceActive(f)}>{active ? '◉' : '◌'}</button>
                  <button type="button" className="btn btn--ghost btn--sm" title="Delete geofence"
                    onClick={() => removeFence(f)}>✕</button>
                </div>
              );
            })}
          </div>
        </DrawPanel>
      )}

      {panel === 'casevacs' && (
        <DrawPanel
          title={`CasEvacs (${casevacs?.length ?? '…'})`}
          onClose={() => { setPanel(null); setCasevacView(null); setCasevacEdit(null); }}
          width={320}
        >
          <div style={{ maxHeight: '55vh', overflowY: 'auto', display: 'grid', gap: 8 }}>
            {casevacs == null ? (
              <div style={{ fontSize: 13, opacity: 0.7 }}>Loading casevacs…</div>
            ) : casevacs.length === 0 ? (
              <div style={{ fontSize: 13, opacity: 0.7 }}>No active CasEvacs — raise one with the ⛑ tool.</div>
            ) : (
              casevacs.map((c) => (
                <div key={c.uid}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: 6 }}>
                    <div style={{ flex: 1, minWidth: 0 }}>
                      <div
                        style={{
                          fontSize: 13, fontWeight: 600, overflow: 'hidden',
                          textOverflow: 'ellipsis', whiteSpace: 'nowrap',
                        }}
                      >
                        {c.title || c.callsign || c.uid}
                      </div>
                      <div style={{ fontSize: 11, opacity: 0.7 }}>
                        {casevacUrgency(c.medevac).label} · {relativeTime(c.receivedAt || c.timestamp)}
                      </div>
                    </div>
                    {cevSend?.uid === c.uid ? (
                      <span style={{ fontSize: 11, fontWeight: 700, color: cevSend.ok ? '#35c3b0' : '#ef4444' }}>
                        {cevSend.ok ? 'SENT TO ALL' : 'SEND FAILED'}
                      </span>
                    ) : (
                      <>
                        <button type="button" className="btn btn--ghost btn--sm" title="Go to on map"
                          onClick={() => flyTo(c.lat, c.lon)}>⌖</button>
                        <button type="button" className="btn btn--ghost btn--sm" title="Broadcast to all TAK clients"
                          onClick={() => broadcastCasevac(c)}>⇡</button>
                        <button type="button" className="btn btn--ghost btn--sm" title="View the 9-line"
                          onClick={() => setCasevacView((v) => (v === c.uid ? null : c.uid))}>
                          {casevacView === c.uid ? '▾' : '▸'}
                        </button>
                        <button type="button" className="btn btn--ghost btn--sm" title="Edit CasEvac (9-line)"
                          onClick={() => {
                            setCasevacView(null);
                            setCasevacEdit((v) => (v === c.uid ? null : c.uid));
                          }}>✎</button>
                        <button type="button" className="btn btn--ghost btn--sm" title="Delete CasEvac"
                          onClick={() => removeCasevac(c)}>✕</button>
                      </>
                    )}
                  </div>
                  {casevacEdit === c.uid && (
                    <CasevacEditForm
                      casevac={c}
                      onReplaced={async (uid) => {
                        await deleteCasevac(uid);
                        const list = await getCasevacs();
                        if (Array.isArray(list)) setCasevacs(list);
                      }}
                      onClose={() => setCasevacEdit(null)}
                    />
                  )}
                  {casevacView === c.uid && (
                    <div
                      style={{
                        margin: '6px 0 2px', padding: 8, fontSize: 12,
                        border: '1px solid var(--line, #26303a)', borderRadius: 8, display: 'grid', gap: 3,
                      }}
                    >
                      {Object.entries(c.medevac || {}).filter(([, v]) => v != null && v !== '').length === 0 ? (
                        <div style={{ opacity: 0.7 }}>No 9-line fields recorded.</div>
                      ) : (
                        Object.entries(c.medevac || {})
                          .filter(([, v]) => v != null && v !== '')
                          .map(([k, v]) => (
                            <div key={k} style={{ display: 'flex', gap: 8 }}>
                              <span style={{ opacity: 0.7, minWidth: 110, textTransform: 'capitalize' }}>
                                {k.replace(/_/g, ' ')}
                              </span>
                              <span style={{ wordBreak: 'break-word' }}>{String(v)}</span>
                            </div>
                          ))
                      )}
                    </div>
                  )}
                </div>
              ))
            )}
          </div>
        </DrawPanel>
      )}

      {fenceForm && (
        <DrawPanel title="New geofence" onClose={cancelFence}>
          <form className="form" onSubmit={submitFence}>
            <label className="field">
              <span className="field__label">Name</span>
              <input className="field__input" autoFocus value={fenceForm.name}
                onChange={(ev) => setFenceForm({ ...fenceForm, name: ev.target.value })} placeholder="e.g. FOB perimeter" />
            </label>
            <label className="field">
              <span className="field__label">Radius (m)</span>
              <input className="field__input" type="number" min="10" value={fenceForm.radius}
                onChange={(ev) => {
                  const r = Math.max(10, Number(ev.target.value) || 0);
                  setFenceForm({ ...fenceForm, radius: r });
                  setFenceRadius(r);
                }} />
            </label>
            <label className="field">
              <span className="field__label">Trigger</span>
              <select className="field__select" value={fenceForm.trigger}
                onChange={(ev) => setFenceForm({ ...fenceForm, trigger: ev.target.value })}>
                <option value="both">Enter &amp; exit</option>
                <option value="enter">Enter</option>
                <option value="exit">Exit</option>
              </select>
            </label>
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy}>{busy ? 'Creating…' : 'Create fence'}</button>
              <button className="btn btn--ghost" type="button" onClick={cancelFence}>Cancel</button>
            </div>
          </form>
        </DrawPanel>
      )}

      {casevacAt && (
        <DrawPanel title="Raise CasEvac" onClose={() => setCasevacAt(null)}>
          <form className="form" onSubmit={submitCasevac}>
            <CasevacFields value={casevacForm} onChange={setCasevacForm} />
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy || !casevacForm.title.trim()}>{busy ? 'Raising…' : 'Raise CasEvac'}</button>
              <button className="btn btn--ghost" type="button" onClick={() => setCasevacAt(null)}>Cancel</button>
            </div>
          </form>
        </DrawPanel>
      )}
    </>
  );
}

// A floating form card anchored beside the map rail.
function DrawPanel({ title, onClose, children, width = 280 }) {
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
