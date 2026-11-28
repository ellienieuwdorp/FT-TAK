// Shared formatting + CoT helpers. Backend values are camelCase JSON;
// affiliations arrive as the enum's string name (Friendly, Hostile, …).

/** MIL-STD-2525 affiliation → marker colour. Falls back to the teal brand. */
export const AFFIL_COLOR = {
  Friendly: '#3987e5',
  Hostile: '#ef4444',
  Neutral: '#22c55e',
  Unknown: '#f59e0b',
};

export function affiliationColor(a) {
  return AFFIL_COLOR[a] ?? '#00928f';
}

/** Short affiliation label for chips (keeps the compound names tidy). */
export function affiliationLabel(a) {
  if (!a) return 'UNKNOWN';
  return String(a)
    .replace(/([a-z])([A-Z])/g, '$1 $2')
    .toUpperCase();
}

/** A self-position report (plotted as a member, not a loose marker). */
export function isPresenceType(type) {
  if (!type) return false;
  return type.startsWith('a-f-G-U') || type.startsWith('a-f-G-E');
}

/** A GeoChat / text message CoT. */
export function isChatType(type) {
  return typeof type === 'string' && type.startsWith('b-t-f');
}

/**
 * Air track: a CoT atom whose battle-dimension (4th hyphen field) is 'A'
 * (e.g. a-f-A-… friendly aircraft). These get the altitude stem on the map.
 */
export function isAirType(type) {
  if (typeof type !== 'string') return false;
  // CoT atom: affiliation-dimension-… e.g. a-f-A-M-F → the battle dimension
  // (Air/Ground/Sea/…) is the THIRD field, index 2. 'A' = Air.
  const p = type.split('-');
  return p[0] === 'a' && p[2] === 'A';
}

/** Feet from height-above-ellipsoid metres, rounded to 50 ft. */
export function altitudeFt(haeMeters) {
  const ft = (Number(haeMeters) || 0) * 3.28084;
  return Math.round(ft / 50) * 50;
}

/** Control/tasking CoT (t-x-…, e.g. force-delete) — never a map object. */
export function isTaskingType(type) {
  return typeof type === 'string' && type.startsWith('t-x');
}

/** An emergency alert beacon (b-a-…). */
export function isAlertType(type) {
  return typeof type === 'string' && type.startsWith('b-a-');
}

/** A CasEvac / 9-line MEDEVAC request (b-r-f-h-c…). */
export function isCasevacType(type) {
  return typeof type === 'string' && type.startsWith('b-r-f-h-c');
}

/** Known TAK emergency alert subtypes → friendly label. */
const ALERT_LABELS = {
  'b-a-o-tbl': '911 Emergency',
  'b-a-o-can': 'Cancel Alert',
  'b-a-o-pan': 'Ring The Bell',
  'b-a-o-opn': 'Troops In Contact',
  'b-a-g': 'Geo-fence Breach',
};

export function alertTypeLabel(type) {
  const t = String(type ?? '');
  if (ALERT_LABELS[t]) return ALERT_LABELS[t];
  // Longest known prefix (so b-a-o-tbl-xxx still resolves).
  const hit = Object.keys(ALERT_LABELS)
    .filter((k) => t.startsWith(k))
    .sort((a, b) => b.length - a.length)[0];
  return hit ? ALERT_LABELS[hit] : t ? t.toUpperCase() : 'ALERT';
}

/** CasEvac urgency from the 9-line fields map → { key, label }. */
export function casevacUrgency(fields) {
  const truthy = (v) => v === true || String(v).toLowerCase() === 'true';
  if (truthy(fields?.urgent)) return { key: 'urgent', label: 'URGENT' };
  if (truthy(fields?.priority)) return { key: 'priority', label: 'PRIORITY' };
  if (truthy(fields?.routine)) return { key: 'routine', label: 'ROUTINE' };
  return { key: 'unknown', label: '—' };
}

/** Affiliation choices for operator-placed/edited markers (CoT ground atoms). */
export const MARKER_TYPES = [
  { value: 'a-u-G', label: 'Unknown' },
  { value: 'a-f-G', label: 'Friendly' },
  { value: 'a-n-G', label: 'Neutral' },
  { value: 'a-h-G', label: 'Hostile' },
];

/**
 * The base ground-atom type (one of MARKER_TYPES) matching a CoT type's
 * affiliation — used to pre-fill the edit form when the original type is a
 * longer atom (e.g. "a-h-G-U-C" → "a-h-G"). Unknown affiliations → a-u-G.
 */
export function baseMarkerType(type) {
  const m = /^a-([fhnu])/.exec(String(type ?? ''));
  return m ? `a-${m[1]}-G` : 'a-u-G';
}

/** Valid, plottable coordinate pair (CotPoint.Unknown lands on 0,0). */
export function validPoint(lat, lon) {
  return (
    lat != null &&
    lon != null &&
    !Number.isNaN(Number(lat)) &&
    !Number.isNaN(Number(lon)) &&
    !(Number(lat) === 0 && Number(lon) === 0)
  );
}

/** Is this frame a map shape (drawing/route/circle/ellipse) rather than a point? */
export function isShapeFrame(f) {
  const type = f?.type ?? '';
  if (type.startsWith('u-d-c-c') && Number(f.circleRadius) > 0 && validPoint(f.lat, f.lon)) {
    return true;
  }
  // Ellipses (u-d-c-e): centre + major/minor axis lengths (+ heading angle).
  if (
    type.startsWith('u-d-c-e') &&
    Number(f.ellipseMajor) > 0 &&
    Number(f.ellipseMinor) > 0 &&
    validPoint(f.lat, f.lon)
  ) {
    return true;
  }
  return (
    (type.startsWith('u-d') || type.startsWith('b-m-r')) &&
    Array.isArray(f.points) &&
    f.points.length >= 2
  );
}

/**
 * Signed 32-bit ARGB int (Android Color, e.g. -65536 = opaque red) → CSS
 * rgba() string. Alpha comes from bits 24-31. Returns null for null/invalid.
 */
export function argbToRgba(v) {
  if (v == null || Number.isNaN(Number(v))) return null;
  const n = Number(v) >>> 0; // reinterpret as unsigned 32-bit
  const a = ((n >>> 24) & 0xff) / 255;
  const r = (n >>> 16) & 0xff;
  const g = (n >>> 8) & 0xff;
  const b = n & 0xff;
  return `rgba(${r}, ${g}, ${b}, ${Math.round(a * 1000) / 1000})`;
}

/** Same ARGB int → opaque CSS rgb() (alpha bits ignored). Null for invalid. */
export function argbToRgb(v) {
  if (v == null || Number.isNaN(Number(v))) return null;
  const n = Number(v) >>> 0;
  return `rgb(${(n >>> 16) & 0xff}, ${(n >>> 8) & 0xff}, ${n & 0xff})`;
}

/** Standard TAK team palette (ATAK team colour names → hex). */
export const TEAM_COLORS = {
  white: '#FFFFFF',
  yellow: '#FFFF00',
  orange: '#FF8000',
  magenta: '#FF00FF',
  red: '#FF0000',
  maroon: '#800000',
  purple: '#800080',
  'dark blue': '#00008B',
  blue: '#0000FF',
  cyan: '#00FFFF',
  teal: '#008080',
  green: '#00FF00',
  'dark green': '#006400',
  brown: '#A52A2A',
};

/** TAK team colour for a member; affiliation colour when missing/unknown. */
export function teamColor(teamName, affiliation = 'Friendly') {
  const hex = TEAM_COLORS[String(teamName ?? '').trim().toLowerCase()];
  return hex ?? affiliationColor(affiliation);
}

/** Neutral grey for standby (5min-24h) members — team colour is live-only. */
export const STANDBY_COLOR = '#8a8f98';

/** First glyph of a callsign, for the avatar circle. */
export function initial(callsign) {
  const s = String(callsign ?? '').trim();
  return s ? s[0].toUpperCase() : '?';
}

/** true when lastSeen is older than `minutes` ago (stale / offline). */
export function isStale(lastSeen, minutes = 5) {
  if (!lastSeen) return true;
  const t = new Date(lastSeen).getTime();
  if (Number.isNaN(t)) return true;
  return Date.now() - t > minutes * 60_000;
}

/** Uppercase relative age, e.g. "JUST NOW", "3 MIN AGO", "2H AGO". */
export function relativeTime(v) {
  if (!v) return '—';
  const t = new Date(v).getTime();
  if (Number.isNaN(t)) return '—';
  const s = Math.max(0, Math.floor((Date.now() - t) / 1000));
  if (s < 10) return 'JUST NOW';
  if (s < 60) return `${s}S AGO`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} MIN AGO`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h}H AGO`;
  const d = Math.floor(h / 24);
  return `${d}D AGO`;
}

/** "14:30:05" local time from an ISO string or ms timestamp. */
export function hhmmss(v) {
  if (!v) return '—';
  const d = new Date(v);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleTimeString('en-GB', {
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  });
}

/** "25 Nov 2026, 14:30" from an ISO string. */
export function dateTime(v) {
  if (!v) return '—';
  const d = new Date(v);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleString('en-GB', {
    day: 'numeric',
    month: 'short',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });
}

/** "48.1000, 11.5000" — fixed-precision lat/lon pair. */
export function coord(lat, lon) {
  if (lat == null || lon == null) return '—';
  const nlat = Number(lat);
  const nlon = Number(lon);
  if (Number.isNaN(nlat) || Number.isNaN(nlon)) return '—';
  return `${nlat.toFixed(4)}, ${nlon.toFixed(4)}`;
}

/** Human-readable byte size, e.g. "1.4 MB". */
export function humanBytes(n) {
  const v = Number(n);
  if (n == null || Number.isNaN(v)) return '—';
  if (v < 1024) return `${v} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let size = v / 1024;
  let i = 0;
  while (size >= 1024 && i < units.length - 1) {
    size /= 1024;
    i += 1;
  }
  return `${size.toFixed(size < 10 ? 1 : 0)} ${units[i]}`;
}

/** Uptime from seconds, e.g. "2d 3h 41m" (drops leading zero units). */
export function duration(seconds) {
  const s = Number(seconds);
  if (seconds == null || Number.isNaN(s) || s < 0) return '—';
  const d = Math.floor(s / 86400);
  const h = Math.floor((s % 86400) / 3600);
  const m = Math.floor((s % 3600) / 60);
  const parts = [];
  if (d) parts.push(`${d}d`);
  if (d || h) parts.push(`${h}h`);
  parts.push(`${m}m`);
  return parts.join(' ');
}

/** First/last chars of a long hash with an ellipsis, e.g. "a1b2c3…9f8e". */
export function truncateHash(hash, head = 8, tail = 4) {
  const s = String(hash ?? '');
  if (s.length <= head + tail + 1) return s || '—';
  return `${s.slice(0, head)}…${s.slice(-tail)}`;
}

/** The last dash-delimited atom of a CoT type, for a compact marker label. */
export function cotTypeLabel(type) {
  if (!type) return '—';
  return String(type);
}
