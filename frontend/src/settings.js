// Operator map preferences, persisted per browser under fttak.settings.*.
//
// A tiny external store (module state + a listener set) so the settings
// panel, the map, and App can all read and react to changes live without
// prop-drilling or a reload. Each setting persists to its own localStorage
// key (fttak.settings.<name>).

import { useEffect, useState } from 'react';

const PREFIX = 'fttak.settings.';

export const SETTING_DEFAULTS = {
  basemap: 'street', // fallback basemap when the user hasn't switched in-map
  fillOpacity: 20, // default shape fill opacity, percent (10-100)
  markerSize: 100, // map object (pin/dot) size factor, percent (50-200)
  showLabels: true, // callsign labels under map pins / on shapes
  showStandby: true, // include 5min-24h "standby" EUDs in roster + map
  trackLabelZoom: 9, // min zoom at which dense-feed (AIS/ADS-B) track labels appear
  renderDistanceKm: 20, // DOM-pin render margin beyond each view edge, km (5-200)
};

function read(key, fallback) {
  try {
    const raw = localStorage.getItem(PREFIX + key);
    if (raw == null) return fallback;
    const v = JSON.parse(raw);
    return typeof v === typeof fallback ? v : fallback;
  } catch {
    return fallback;
  }
}

let state = Object.fromEntries(
  Object.entries(SETTING_DEFAULTS).map(([k, d]) => [k, read(k, d)])
);

const listeners = new Set();

/** Current settings snapshot (non-reactive — for module-level readers). */
export function getSettings() {
  return state;
}

/** Merge a partial update, persist it, and notify all subscribers. */
export function saveSettings(patch) {
  state = { ...state, ...patch };
  for (const [k, v] of Object.entries(patch)) {
    try {
      localStorage.setItem(PREFIX + k, JSON.stringify(v));
    } catch {
      /* storage unavailable — settings stay session-local */
    }
  }
  for (const fn of listeners) fn(state);
}

/** Live settings hook — re-renders the component on any saveSettings(). */
export function useSettings() {
  const [s, setS] = useState(state);
  useEffect(() => {
    listeners.add(setS);
    setS(state); // catch a change between first render and subscription
    return () => listeners.delete(setS);
  }, []);
  return s;
}
