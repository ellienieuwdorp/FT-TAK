// Operator map preferences, persisted per browser under fttak.settings.*.
//
// A tiny external store (module state + a listener set) so the settings
// panel, the map, and App can all read and react to changes live without
// prop-drilling or a reload. Each setting persists to its own localStorage
// key (fttak.settings.<name>).
//
// Defaults are two-layered: the built-in SETTING_DEFAULTS below, overlaid by
// admin-set server-wide defaults fetched from /api/map-defaults at app start
// (loadServerDefaults). A server default replaces the built-in fallback for
// every key the user has NOT overridden locally — a localStorage entry marks
// an override and always wins on that browser.

import { useEffect, useState } from 'react';
import { getMapDefaults } from './api.js';

const PREFIX = 'fttak.settings.';

export const SETTING_DEFAULTS = {
  basemap: 'street', // fallback basemap when the user hasn't switched in-map
  defaultMapMode: '2d', // view mode on first load: '2d' | '3d' | '3dplus' (a saved view wins)
  fillOpacity: 20, // default shape fill opacity, percent (10-100)
  markerSize: 100, // map object (pin/dot) size factor, percent (50-200)
  labelSize: 100, // map label text size factor, percent (50-200)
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

// ---- server-wide defaults ---------------------------------------------------

let serverDefaults = {}; // admin-set defaults from /api/map-defaults (flat key→value)
let serverDefaultsLoaded = false;

/**
 * The effective defaults: built-ins overlaid by the server-wide admin
 * defaults. What a setting resets to when the local override goes away.
 */
export function getEffectiveDefaults() {
  return { ...SETTING_DEFAULTS, ...serverDefaults };
}

/**
 * Fetch the admin-set server defaults once and fold them into the live state
 * for every key the user hasn't overridden locally (no fttak.settings.<key>
 * in localStorage). Async and best-effort: until it resolves (or when it
 * fails — offline, not yet signed in) the built-in fallbacks stay in effect.
 * Safe to call again (e.g. right after login); later calls no-op once a
 * fetch has succeeded.
 */
export async function loadServerDefaults() {
  if (serverDefaultsLoaded) return;
  const fetched = await getMapDefaults();
  if (!fetched || typeof fetched !== 'object' || Array.isArray(fetched)) return;
  serverDefaultsLoaded = true;

  serverDefaults = {};
  const patch = {};
  for (const [k, v] of Object.entries(fetched)) {
    const builtin = SETTING_DEFAULTS[k];
    // Type-check against the built-in when the key is known; unknown keys
    // (e.g. a newer server) pass through untouched.
    if (builtin !== undefined && typeof v !== typeof builtin) continue;
    serverDefaults[k] = v;
    let overridden = false;
    try {
      overridden = localStorage.getItem(PREFIX + k) != null;
    } catch {
      /* storage unavailable — treat as not overridden */
    }
    if (!overridden) patch[k] = v;
  }

  if (Object.keys(patch).length > 0) {
    state = { ...state, ...patch };
    for (const fn of listeners) fn(state); // live components pick up the merge
  }
}

loadServerDefaults(); // fire-and-forget at app start
