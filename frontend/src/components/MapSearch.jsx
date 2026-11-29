// Operator-map search: find an on-map object (member / marker) OR a spot by
// coordinates OR a place name / address.
//
// As you type, matching members & markers already on the map show instantly
// (no network) — click one to fly to it. Coordinates ("52.3779, 11.8214",
// optional N/S/E/W) fly there immediately. Anything else is forward-geocoded
// through the server's Nominatim proxy; a dropped teal pin marks the last place
// hit until cleared.

import { useEffect, useMemo, useRef, useState } from 'react';
import maplibregl from 'maplibre-gl';
import { geocode } from '../api.js';

// Pull the best human label + a matchable haystack out of a member/marker,
// whatever exact shape it has.
function objLabel(m) {
  return m.callsign || m.name || m.title || m.type || m.uid || '';
}
function objHaystack(m) {
  return `${m.callsign || ''} ${m.name || ''} ${m.title || ''} ${m.type || ''} ${m.uid || ''}`.toLowerCase();
}

// Parse a lat/lon string. Accepts "lat, lon" or "lat lon", decimal degrees,
// an optional ° and N/S/E/W suffix/prefix. Returns { lat, lon } or null.
function parseCoords(input) {
  const s = input.trim().replace(/°/g, ' ');
  // pull up to two signed decimals, each with an optional hemisphere letter
  const m = s.match(
    /^\s*([NSns]\s*)?(-?\d{1,2}(?:\.\d+)?)\s*([NSns])?\s*[, ]\s*([EWew]\s*)?(-?\d{1,3}(?:\.\d+)?)\s*([EWew])?\s*$/,
  );
  if (!m) return null;
  let lat = parseFloat(m[2]);
  let lon = parseFloat(m[5]);
  if (!Number.isFinite(lat) || !Number.isFinite(lon)) return null;
  const latH = (m[1] || m[3] || '').trim().toUpperCase();
  const lonH = (m[4] || m[6] || '').trim().toUpperCase();
  if (latH === 'S') lat = -Math.abs(lat);
  if (latH === 'N') lat = Math.abs(lat);
  if (lonH === 'W') lon = -Math.abs(lon);
  if (lonH === 'E') lon = Math.abs(lon);
  if (Math.abs(lat) > 90 || Math.abs(lon) > 180) return null;
  return { lat, lon };
}

// Trim Nominatim's long display_name to a readable primary + secondary.
function splitName(name) {
  const parts = String(name || '').split(',').map((p) => p.trim());
  return { primary: parts[0] || name, secondary: parts.slice(1, 4).join(', ') };
}

const PIN_SVG =
  '<svg width="26" height="34" viewBox="0 0 26 34" fill="none" xmlns="http://www.w3.org/2000/svg">' +
  '<path d="M13 33C13 33 24 21.5 24 13A11 11 0 1 0 2 13C2 21.5 13 33 13 33Z" fill="#00928f" stroke="#e9f3f1" stroke-width="2"/>' +
  '<circle cx="13" cy="13" r="4" fill="#e9f3f1"/></svg>';

export default function MapSearch({ mapRef, onGoTo, members, markers }) {
  const [q, setQ] = useState('');
  const [results, setResults] = useState(null); // null | [] | [hit] — geocode (places)
  const [busy, setBusy] = useState(false);
  const [msg, setMsg] = useState(null); // transient status (e.g. coords / error)
  const [open, setOpen] = useState(false); // dropdown visible
  const markerRef = useRef(null);
  const boxRef = useRef(null);

  // On-map index: members + markers already on the net, searched locally.
  const index = useMemo(() => {
    const out = [];
    for (const m of members ?? []) {
      out.push({ kind: 'member', raw: m, label: objLabel(m) || 'EUD', sub: m.team || m.role || 'Member', hay: objHaystack(m) });
    }
    for (const m of markers ?? []) {
      out.push({ kind: 'marker', raw: m, label: objLabel(m) || 'Marker', sub: m.type || m.uid || '', hay: objHaystack(m) });
    }
    return out;
  }, [members, markers]);

  const dropPin = (lat, lon) => {
    const map = mapRef?.current;
    if (!map) return;
    if (markerRef.current) markerRef.current.remove();
    const el = document.createElement('div');
    el.innerHTML = PIN_SVG;
    el.style.cursor = 'pointer';
    el.title = `${lat.toFixed(5)}, ${lon.toFixed(5)}`;
    markerRef.current = new maplibregl.Marker({ element: el, anchor: 'bottom' })
      .setLngLat([lon, lat])
      .addTo(map);
  };

  const flyAndPin = (lat, lon) => {
    onGoTo?.({ lat, lon });
    dropPin(lat, lon);
  };

  const submit = async (e) => {
    e?.preventDefault?.();
    const text = q.trim();
    if (!text) return;
    setMsg(null);

    const coords = parseCoords(text);
    if (coords) {
      setResults(null); setOpen(false);
      flyAndPin(coords.lat, coords.lon);
      setMsg(`${coords.lat.toFixed(5)}, ${coords.lon.toFixed(5)}`);
      return;
    }

    // Exact on-map hit? Fly to it instead of hitting the network.
    const exact = index.filter((it) => it.hay.includes(text.toLowerCase()));
    if (exact.length === 1) { pickLocal(exact[0]); return; }

    setBusy(true);
    const hits = await geocode(text);
    setBusy(false);
    if (!Array.isArray(hits)) {
      setResults([]); setOpen(true);
      setMsg('Search unavailable');
      return;
    }
    if (hits.length === 0) {
      setResults([]); setOpen(true);
      setMsg('No matches');
      return;
    }
    if (hits.length === 1) {
      setResults(null); setOpen(false);
      flyAndPin(hits[0].lat, hits[0].lon);
      setMsg(splitName(hits[0].name).primary);
      return;
    }
    setResults(hits); setOpen(true);
  };

  const pick = (hit) => {
    setResults(null); setOpen(false);
    setMsg(splitName(hit.name).primary);
    flyAndPin(hit.lat, hit.lon);
  };

  // Fly to an on-map object (member/marker) — no dropped pin, it's already drawn.
  const pickLocal = (it) => {
    setResults(null); setOpen(false);
    setMsg(it.label);
    onGoTo?.(it.raw);
    if (markerRef.current) { markerRef.current.remove(); markerRef.current = null; }
  };

  const clear = () => {
    setQ('');
    setResults(null); setOpen(false);
    setMsg(null);
    if (markerRef.current) {
      markerRef.current.remove();
      markerRef.current = null;
    }
  };

  // Close the result list on an outside click; drop the pin on unmount.
  useEffect(() => {
    const onDoc = (e) => {
      if (boxRef.current && !boxRef.current.contains(e.target)) { setResults(null); setOpen(false); }
    };
    document.addEventListener('mousedown', onDoc);
    return () => {
      document.removeEventListener('mousedown', onDoc);
      if (markerRef.current) markerRef.current.remove();
    };
  }, []);

  // Live on-map matches (members + markers) — hidden while entering coordinates.
  const trimmed = q.trim().toLowerCase();
  const localMatches = (trimmed && !parseCoords(q))
    ? index.filter((it) => it.hay.includes(trimmed)).slice(0, 7)
    : [];

  return (
    <div className="map-search" ref={boxRef}>
      <form className="map-search__bar" onSubmit={submit}>
        <svg className="map-search__icon" width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden="true">
          <circle cx="11" cy="11" r="7" /><path d="m21 21-4.3-4.3" />
        </svg>
        <input
          className="map-search__input"
          type="search"
          value={q}
          onChange={(e) => { setQ(e.target.value); setMsg(null); setOpen(true); }}
          onFocus={() => setOpen(true)}
          placeholder="Search markers, members, place, or lat, lon"
          aria-label="Search the map"
          autoComplete="off"
        />
        {busy && <span className="map-search__spin" aria-hidden="true" />}
        {(q || markerRef.current) && (
          <button type="button" className="map-search__clear" onClick={clear} aria-label="Clear search">✕</button>
        )}
      </form>

      {msg && !results && !(open && localMatches.length > 0) && <div className="map-search__msg">{msg}</div>}

      {open && localMatches.length > 0 && (
        <ul className="map-search__results">
          <li className="map-search__group">On map · {localMatches.length}</li>
          {localMatches.map((it, i) => (
            // eslint-disable-next-line react/no-array-index-key
            <li key={`${it.kind}-${it.raw.uid || i}`}>
              <button type="button" onClick={() => pickLocal(it)}>
                <span className="map-search__r-primary">
                  <span className="map-search__kind" aria-hidden="true">{it.kind === 'member' ? '◎' : '◆'}</span>{it.label}
                </span>
                {it.sub && <span className="map-search__r-secondary">{it.sub}</span>}
              </button>
            </li>
          ))}
        </ul>
      )}

      {open && Array.isArray(results) && results.length > 0 && (
        <ul className="map-search__results">
          {results.map((hit, i) => {
            const { primary, secondary } = splitName(hit.name);
            return (
              // eslint-disable-next-line react/no-array-index-key
              <li key={i}>
                <button type="button" onClick={() => pick(hit)}>
                  <span className="map-search__r-primary">{primary}</span>
                  {secondary && <span className="map-search__r-secondary">{secondary}</span>}
                  <span className="map-search__r-coord">{hit.lat.toFixed(4)}, {hit.lon.toFixed(4)}</span>
                </button>
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}
