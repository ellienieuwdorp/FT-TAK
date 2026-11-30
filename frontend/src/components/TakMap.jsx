// Full-bleed MapLibre GL map with imperatively-managed TAK markers.
//
// The React tree owns the data (members = EUDs, markers = live CoT events);
// this component diffs that data against the live maplibre-gl Marker instances
// so incoming `cot` frames move pins without tearing the DOM down (elements
// are only rebuilt when a pin's rendered signature actually changes — see the
// reconcile effect). Base layer is key-free raster (OSM / Esri satellite).
//
// Symbology: CoT atoms render as MIL-STD-2525 symbols (milsymbol, see
// milsym.js); non-atom point CoT keeps the coloured dot. Frames that carry a
// vertex ring (drawing shapes u-d-*, routes b-m-r-*) or a circle radius
// (u-d-c-c) render as GeoJSON fill/line layers under the icon overlay.
//
// Marker placement: an "Add marker" toolbar toggle arms a one-shot mode —
// clicking the map opens a small inline form (name + affiliation) that posts
// to /api/markers; the pin itself then arrives through the normal CoT flow.
//
// The basemap choice and camera (center+zoom) persist to localStorage and are
// restored before first render, so a refresh returns to the same view.

import { useEffect, useRef, useState } from 'react';
import maplibregl from 'maplibre-gl';
import {
  addMissionItems, createMarker, updateMarker, sendCot, getMapSources, getToken,
  getOfflineMapLayers, getOfflineMaps, estimateOfflineMap, createOfflineMap, getMe,
  estimateOfflinePackage, composeOfflinePackage, getMapPackages3d, getMissions, getTeams,
  getGeofences, updateGeofence, deleteGeofence,
  getImageOverlays, updateImageOverlay, deleteImageOverlay, imageOverlayTilesUrl,
  getVideos, deleteVideo, getMapPackages,
} from '../api.js';
import { Field, SelectField } from './Field.jsx';
import { useConfirm } from './ConfirmDialog.jsx';
import MapSettings from './MapSettings.jsx';
import MapLegend from './MapLegend.jsx';
import MapDrawTools from './MapDrawTools.jsx';
import FocusAreaTool from './FocusAreaTool.jsx';
import ElevationTool from './ElevationTool.jsx';
import VideoTool from './VideoTool.jsx';
import { cotTypeToSidc, sidcIcon } from '../milsym.js';
import { getSettings, useSettings } from '../settings.js';
import {
  affiliationColor,
  alertTypeLabel,
  argbToRgb,
  argbToRgba,
  baseMarkerType,
  casevacUrgency,
  isAlertType,
  isCasevacType,
  isShapeFrame,
  isAirType,
  altitudeFt,
  isStale,
  coord,
  dateTime,
  affiliationLabel,
  teamColor,
  validPoint,
  MARKER_TYPES,
  STANDBY_COLOR,
} from '../format.js';

const EMERGENCY_RED = '#ef4444';
const VIDEO_BLUE = '#38bdf8';

// Base maps — all key-free. "Dark" is OpenStreetMap darkened with raster paint
// (so it matches the control-surface theme without a paid dark-tile key),
// plus plain Street and Esri Satellite, switchable in-map.
//
// Tiles go through the server's caching proxy (/api/tiles) rather than straight
// to the providers: one upstream fetch serves every client of this deployment,
// which is what OSM's tile usage policy asks for. transformRequest (below)
// attaches the bearer token the proxy requires.
const tileProxyUrl = (source) => `${window.location.origin}/api/tiles/${source}/{z}/{x}/{y}`;

// Map Studio's generated vector packages (OpenMapTiles schema, Planetiler) —
// building footprints + render_height/render_min_height for 3D extrusion.
// One source/layer pair, re-pointed at whichever package is selected.
const BUILDINGS_PREFIX = 'studio-buildings'; // source/layer id prefix, one pair per package
const buildingsTileUrl = (pkg) => `${window.location.origin}/api/mapstudio/tiles/${pkg}/{z}/{x}/{y}.pbf`;
// [w,s,e,n] overlap test — does a package's bounds intersect the viewport?
const bboxIntersects = (a, b) => Array.isArray(a) && a.length === 4
  && a[0] <= b[2] && a[2] >= b[0] && a[1] <= b[3] && a[3] >= b[1];
const sameNames = (a, b) => a.length === b.length && [...a].sort().join('|') === [...b].sort().join('|');

// The DEM source that drives 3D terrain. Declared in the style so it is always
// available for setTerrain, but it fetches NO tiles until terrain is switched
// on — 2D operators pay nothing. Terrarium-encoded, via the caching proxy.
const TERRAIN_SOURCE = 'terrain-dem';
const TERRAIN_EXAGGERATION = 1.4; // makes real relief read like the recon view without caricaturing it

// Map view modes, in cycle order: flat map → 3D terrain (air/sea tracks render
// as instanced 3D models, see models3d.js) → 3D+ (EUD members and plain
// markers model too). '3d'/'3dplus' both keep real terrain on.
const MAP_MODES = ['2d', '3d', '3dplus'];

const SOURCES = {
  osm: {
    type: 'raster',
    tiles: [tileProxyUrl('osm')],
    tileSize: 256,
    maxzoom: 19,
    attribution: '© OpenStreetMap contributors',
  },
  esri: {
    type: 'raster',
    tiles: [tileProxyUrl('esri')],
    tileSize: 256,
    maxzoom: 19,
    attribution: 'Esri, Maxar',
  },
  topo: {
    type: 'raster',
    tiles: [tileProxyUrl('topo')],
    tileSize: 256,
    maxzoom: 19,
    attribution: 'Esri, USGS, NOAA — topographic',
  },
  [TERRAIN_SOURCE]: {
    type: 'raster-dem',
    tiles: [tileProxyUrl('terrarium')],
    tileSize: 256,
    encoding: 'terrarium',
    maxzoom: 15,
    attribution: 'Elevation: Mapzen / AWS Terrain Tiles',
  },
};

/**
 * Enable or disable real 3D terrain: imagery (satellite, topo, street) drapes
 * over the DEM so mountains have true relief, not just a tilted flat map. Safe
 * to call before the style finishes loading and idempotent. Sky is best-effort
 * (older MapLibre builds may lack setSky) so terrain never fails on its account.
 */
function applyTerrain(map, on) {
  if (!map) return;
  // setTerrain only needs the style PARSED (style._loaded) — NOT every source
  // loaded. isStyleLoaded() is the stricter "all sources loaded" check, which is
  // routinely false right after the load handler adds the shape/track geojson
  // sources (a refresh with 3D saved), and while a live-CoT setData or the DEM's
  // own tile reload is in flight (a 2D⇄3D toggle during live data). Gating on it
  // sent those re-applies into map.once('load') — a listener that has ALREADY
  // fired and never runs again — so terrain silently never re-applied after the
  // first time: flat-but-tilted map on refresh, and terrain not coming back on
  // 2D→3D→2D→3D. Apply directly (setTerrain throws only when the style isn't
  // parsed yet, BEFORE mutating anything); defer to 'load' only in that case.
  try {
    map.setTerrain(on ? { source: TERRAIN_SOURCE, exaggeration: TERRAIN_EXAGGERATION } : null);
  } catch {
    map.once('load', () => applyTerrain(map, on)); // pre-first-load only; 'load' still fires
    return;
  }
  try {
    map.setSky(
      on
        ? {
            'sky-color': '#0a1626',
            'horizon-color': '#8aa0b6',
            'fog-color': '#c7d4e0',
            'sky-horizon-blend': 0.6,
            'horizon-fog-blend': 0.55,
            'fog-ground-blend': 0.1,
          }
        : undefined
    );
  } catch {
    /* setSky unavailable on this build — terrain still renders */
  }
}

/**
 * Point the Map Studio 3D buildings overlay at a SET of generated packages (one
 * vector source + fill-extrusion layer each). Safe before the style finishes
 * loading (same "Style is not done loading" hazard as applyTerrain) and
 * idempotent — it tears down every existing studio-buildings source/layer and
 * re-adds exactly `names`. Pass [] to turn the overlay off.
 */
function applyBuildings(map, names) {
  if (!map) return;
  if (!map.isStyleLoaded()) {
    // Apply as soon as the STYLE is ready — not once('load') (already fired by
    // refresh-time, so it never runs) and not once('idle') (waits for ALL base
    // + DEM tiles to settle, which is what made buildings crawl in after a
    // refresh). 'styledata' fires the moment the style finishes, so the layer
    // is added immediately and its tiles start fetching right away.
    const onReady = () => {
      if (!map.isStyleLoaded()) return;
      map.off('styledata', onReady);
      map.off('idle', onReady);
      applyBuildings(map, names);
    };
    map.on('styledata', onReady);   // fast path: style parsed (plain refresh)
    // Switching INTO 3D turns terrain on (setTerrain), which leaves
    // isStyleLoaded() transiently false while DEM tiles load — and that settle
    // fires 'idle'/'sourcedata', NOT 'styledata'. Without this listener the
    // AUTO buildings apply deferred here on the mode switch would never fire,
    // so 3D buildings only ever appeared on a manual (post-settle) select.
    map.on('idle', onReady);
    return;
  }
  const want = Array.isArray(names) ? names : [];
  try {
    const style = map.getStyle();
    // Remove layers first (a source with a live layer can't be removed), then sources.
    for (const l of (style?.layers ?? []).map((x) => x.id)) {
      if (l.startsWith(BUILDINGS_PREFIX) && map.getLayer(l)) map.removeLayer(l);
    }
    for (const s of Object.keys(style?.sources ?? {})) {
      if (s.startsWith(BUILDINGS_PREFIX) && map.getSource(s)) map.removeSource(s);
    }
    // Insert buildings ABOVE base rasters AND all image/tile overlays (ovl-*),
    // but below shapes/markers — so a GRG / image overlay renders UNDER the 3D
    // buildings instead of covering them. (Overlays also anchor at "first
    // non-base", so without skipping ovl-* the z-order was whoever-added-last,
    // and buildings re-assert on every view change — hence the fl/flicker.)
    const firstNonBase = map.getStyle()?.layers?.find(
      (l) => !l.id.startsWith('base-') && !l.id.startsWith('ovl-'),
    )?.id;
    for (const pkg of want) {
      const sid = `${BUILDINGS_PREFIX}-${pkg}`;
      // Source minzoom 13: building-only packages carry tiles ONLY at z13-14
      // (OpenMapTiles' building layer floor), so requesting z0-12 just 404-storms
      // the server and makes the overlay look like it's "struggling in" — nothing
      // below z13 is drawn anyway (the extrusion layer gates at 13). maxzoom 14 =
      // the top tile; MapLibre overzooms it when you zoom past 14 so buildings
      // stay visible.
      map.addSource(sid, { type: 'vector', tiles: [buildingsTileUrl(pkg)], minzoom: 13, maxzoom: 14 });
      map.addLayer({
        id: `${BUILDINGS_PREFIX}-3d-${pkg}`,
        type: 'fill-extrusion',
        source: sid,
        'source-layer': 'building',
        // OpenMapTiles carries buildings from z13; gate there (not 14) so a
        // tilted 3D view — whose centre zoom often reads ~13 — still extrudes.
        minzoom: 13,
        paint: {
          'fill-extrusion-color': ['coalesce', ['get', 'colour'], '#9aa5b1'],
          // Most OSM buildings carry no height tag — Planetiler falls back to a
          // floor-count/default estimate, so most extrusions are a generic box,
          // not a surveyed height. Still reads far better than a flat footprint.
          'fill-extrusion-height': ['coalesce', ['get', 'render_height'], 8],
          'fill-extrusion-base': ['coalesce', ['get', 'render_min_height'], 0],
          'fill-extrusion-opacity': 0.85,
        },
      }, firstNonBase);
    }
  } catch (err) {
    console.warn('3D buildings toggle failed', err);
  }
}
const BASEMAPS = [
  { id: 'street', label: 'Street', icon: '🗺', source: 'osm', paint: {} },
  { id: 'dark', label: 'Dark', icon: '🌙', source: 'osm', paint: { 'raster-brightness-max': 0.7, 'raster-saturation': -0.35 } },
  { id: 'satellite', label: 'Satellite', icon: '🛰', source: 'esri', paint: {} },
  { id: 'topo', label: 'Topo', icon: '🏔', source: 'topo', paint: {} },
];
const DEFAULT_BASE = 'street';

/** Rough source-protocol tag for the Layers panel (display only). */
function sourceKind(url = '') {
  const u = url.toLowerCase();
  if (u.includes('wmts') || u.includes('/wmts')) return 'WMTS';
  if (u.includes('service=wms') || u.includes('/wms')) return 'WMS';
  return 'XYZ';
}

// ---- render distance ----
// Only objects within the viewport plus this margin become DOM markers; the
// margin keeps ordinary pans seamless while sparing the DOM from rendering
// the whole world's pins. The GPU track layer culls itself and is untouched.
// The margin is the operator-tunable "Render distance" setting (km beyond
// each view edge); out-of-range/garbage values fall back to the default.
const RENDER_KM_DEFAULT = 20;

function renderMarginKm(v) {
  const n = Number(v);
  return Number.isFinite(n) && n >= 5 && n <= 200 ? n : RENDER_KM_DEFAULT;
}

/** Current viewport expanded by the render margin (degrees, lat clamped). */
function expandedBounds(map, marginKm = RENDER_KM_DEFAULT) {
  const b = map.getBounds();
  // km → degrees: 1° lat ≈ 111 km; longitude shrinks by cos(lat), guarded
  // near the poles so the pad never explodes to infinity.
  const latMargin = marginKm / 111;
  const midLat = (b.getNorth() + b.getSouth()) / 2;
  const lonMargin = marginKm / (111 * Math.max(0.2, Math.cos((midLat * Math.PI) / 180)));
  return {
    w: b.getWest() - lonMargin,
    e: b.getEast() + lonMargin,
    s: Math.max(-85, b.getSouth() - latMargin),
    n: Math.min(85, b.getNorth() + latMargin),
  };
}

// MapLibre bounds can run past ±180 when panned across the antimeridian, so
// check the point and both wrapped copies.
const inRenderDistance = (lat, lon, b) =>
  lat >= b.s && lat <= b.n &&
  ((lon >= b.w && lon <= b.e) ||
    (lon + 360 >= b.w && lon + 360 <= b.e) ||
    (lon - 360 >= b.w && lon - 360 <= b.e));

// Per-source overlay prefs ({ [id]: { on, opacity } }), persisted per browser.
const OVERLAY_KEY = 'fttak.map.overlays';

function loadOverlayPrefs() {
  try {
    return JSON.parse(localStorage.getItem(OVERLAY_KEY)) || {};
  } catch {
    return {};
  }
}

// localStorage keys for map persistence (basemap + camera).
const BASE_KEY = 'fttak.map.base';
const VIEW_KEY = 'fttak.map.view';

/**
 * The basemap to show: an explicit in-map choice wins, then the settings
 * panel's default, then street.
 */
function savedBase() {
  const b = localStorage.getItem(BASE_KEY);
  if (BASEMAPS.some((x) => x.id === b)) return b;
  const d = getSettings().basemap;
  return BASEMAPS.some((x) => x.id === d) ? d : DEFAULT_BASE;
}

/**
 * The persisted camera ({ lng, lat, zoom, bearing, pitch }) or null — the
 * full pose round-trips so a rotated/tilted view survives refresh exactly.
 */
function savedView() {
  try {
    const v = JSON.parse(localStorage.getItem(VIEW_KEY));
    if (
      v &&
      Number.isFinite(v.lng) &&
      Number.isFinite(v.lat) &&
      Number.isFinite(v.zoom) &&
      Math.abs(v.lat) <= 90
    ) {
      return {
        ...v,
        bearing: Number.isFinite(v.bearing) ? v.bearing : 0,
        pitch: Number.isFinite(v.pitch) ? v.pitch : 0,
        terrain: v.terrain === true,
        // Back-compat: views saved before 3D+ carry only the terrain boolean.
        mode: MAP_MODES.includes(v.mode) ? v.mode : (v.terrain === true ? '3d' : '2d'),
      };
    }
  } catch {
    /* corrupt entry — fall through */
  }
  return null;
}

function buildStyle(initialBase) {
  return {
    version: 8,
    // Glyph source for GL text layers (the GPU track-label layer). Without it,
    // MapLibre silently renders no symbol text. Self-hosted from the web build
    // (frontend/public/font/) so labels work with no external dependency and in
    // air-gapped deployments — Noto Sans Regular, ASCII + Latin ranges, which
    // cover callsigns.
    glyphs: `${import.meta.env.BASE_URL}font/{fontstack}/{range}.pbf`,
    sources: SOURCES,
    layers: BASEMAPS.map((b) => ({
      id: `base-${b.id}`,
      type: 'raster',
      source: b.source,
      layout: { visibility: b.id === initialBase ? 'visible' : 'none' },
      paint: b.paint,
    })),
  };
}

class BasemapControl {
  constructor(initialBase) {
    this._active = initialBase;
    this._buttons = new Map();
    // All selectable base-layer ids — built-ins plus server map sources added
    // at runtime via addDynamic().
    this._ids = BASEMAPS.map((b) => b.id);
  }

  onAdd(map) {
    this._map = map;
    const el = document.createElement('div');
    el.className = 'maplibregl-ctrl maplibregl-ctrl-group basemap-ctrl';
    el.style.cssText = 'display:flex;overflow:hidden';
    for (const b of BASEMAPS) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.textContent = b.icon; // compact icon; full name in the tooltip
      btn.title = b.label;
      btn.setAttribute('aria-label', b.label);
      btn.style.cssText =
        'padding:4px 8px;border:none;background:#15171b;color:#c3c9cf;font-size:14px;line-height:1;' +
        'cursor:pointer;width:auto;height:auto';
      btn.onclick = () => {
        this.activate(b.id);
        localStorage.setItem(BASE_KEY, b.id); // explicit choice wins over the default
      };
      this._buttons.set(b.id, btn);
      el.appendChild(btn);
    }
    this._el = el;
    this._paintButtons();
    return el;
  }

  /** Switch the visible base layer + button highlight (does not persist). */
  activate(id) {
    if (!this._ids.includes(id) || !this._map) return;
    this._active = id;
    try {
      for (const bid of this._ids) {
        this._map.setLayoutProperty(`base-${bid}`, 'visibility', bid === id ? 'visible' : 'none');
      }
    } catch {
      /* style not ready — initial visibility already matches */
    }
    this._paintButtons();
  }

  _paintButtons() {
    for (const [id, btn] of this._buttons) {
      btn.style.background = id === this._active ? '#00928f' : '#15171b';
      btn.style.color = id === this._active ? '#fff' : '#c3c9cf';
    }
  }

  onRemove() {
    this._el?.remove();
    this._map = null;
  }
}

/**
 * Explicit view-mode toggle cycling 2D → 3D → 3D+. 3D turns on real terrain
 * (imagery draped over the DEM) and tilts to ~60° pitch so the relief reads;
 * 3D+ keeps terrain and additionally renders tracks, members and markers as
 * instanced 3D models (models3d.js); 2D removes terrain and animates flat.
 * Mode state lives in TakMap (getMode/setMode — the reconcile routes frames by
 * it) and persists with the camera view. The button label shows the NEXT mode
 * in the cycle, matching the old 2-state behaviour.
 */
class TerrainControl {
  constructor({ getMode, setMode } = {}) {
    this._getMode = getMode ?? (() => '2d');
    this._setMode = setMode ?? (() => {});
  }

  onAdd(map) {
    this._map = map;
    const el = document.createElement('div');
    el.className = 'maplibregl-ctrl maplibregl-ctrl-group';
    el.style.cssText = 'display:flex';
    // A 3-segment selector — every mode is visible and one click away, instead
    // of a single button that cycles and only shows the next mode.
    const LABEL = { '2d': '2D', '3d': '3D', '3dplus': '3D+' };
    const TITLE = {
      '2d': 'Flat map',
      '3d': '3D terrain — drape the map over real elevation',
      '3dplus': '3D+ — also render aircraft and vessels as 3D models',
    };
    this._btns = {};
    for (const m of MAP_MODES) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.style.cssText =
        'padding:4px 9px;border:none;border-right:1px solid #0b0d10;background:#15171b;color:#c3c9cf;' +
        'font:600 11px/1 Lato,sans-serif;letter-spacing:.5px;text-transform:uppercase;cursor:pointer;width:auto;height:auto';
      btn.textContent = LABEL[m];
      btn.title = TITLE[m];
      btn.onclick = () => { this._setMode(m); this._paint(); }; // setter owns terrain/pitch/persistence
      this._btns[m] = btn;
      el.appendChild(btn);
    }
    this._onChange = () => this._paint();
    map.on('terrain', this._onChange);
    map.on('pitch', this._onChange);
    // 3D → 3D+ changes neither terrain nor pitch, so also repaint on the
    // component's mode announcement (same window-event idiom as overlays).
    window.addEventListener('fttak:mapmode', this._onChange);
    this._el = el;
    this._paint();
    return el;
  }

  _paint() {
    if (!this._map || !this._btns) return;
    const mode = this._getMode();
    for (const m of MAP_MODES) {
      const on = m === mode;
      const b = this._btns[m];
      b.style.background = on ? '#00928f' : '#15171b';
      b.style.color = on ? '#fff' : '#c3c9cf';
      b.style.fontWeight = on ? '700' : '600';
    }
  }

  onRemove() {
    this._map?.off('terrain', this._onChange);
    this._map?.off('pitch', this._onChange);
    window.removeEventListener('fttak:mapmode', this._onChange);
    this._el?.remove();
    this._map = null;
  }
}

const DEFAULT_CENTER = [11.5, 48.1];
const DEFAULT_ZOOM = 5;

// ---------- Shapes (drawing polygons, routes, circles) ----------
// (isShapeFrame / validPoint live in format.js — the roster needs them too.)

/** Geodesic circle ring (≈64 segments) around [lat, lon], radius in meters. */
function circleRing(lat, lon, radiusM, segments = 64) {
  const R = 6371000;
  const d = radiusM / R;
  const lat1 = (lat * Math.PI) / 180;
  const lon1 = (lon * Math.PI) / 180;
  const ring = [];
  for (let i = 0; i <= segments; i += 1) {
    const brg = (i / segments) * 2 * Math.PI;
    const lat2 = Math.asin(
      Math.sin(lat1) * Math.cos(d) + Math.cos(lat1) * Math.sin(d) * Math.cos(brg)
    );
    const lon2 =
      lon1 +
      Math.atan2(
        Math.sin(brg) * Math.sin(d) * Math.cos(lat1),
        Math.cos(d) - Math.sin(lat1) * Math.sin(lat2)
      );
    ring.push([(lon2 * 180) / Math.PI, (lat2 * 180) / Math.PI]);
  }
  return ring;
}

/**
 * Geodesic-approx ellipse ring (u-d-c-e): semi-axes in meters, heading in
 * degrees clockwise from true north (ATAK's ellipse angle convention). Each
 * parametric point becomes a bearing+distance destination from the centre,
 * so it degrades exactly like circleRing does at high latitudes.
 */
function ellipseRing(lat, lon, semiMajorM, semiMinorM, headingDeg, segments = 64) {
  const R = 6371000;
  const lat1 = (lat * Math.PI) / 180;
  const lon1 = (lon * Math.PI) / 180;
  const head = ((headingDeg || 0) * Math.PI) / 180;
  const ring = [];
  for (let i = 0; i <= segments; i += 1) {
    const t = (i / segments) * 2 * Math.PI;
    const x = semiMajorM * Math.cos(t); // along the major axis
    const y = semiMinorM * Math.sin(t); // along the minor axis
    const d = Math.hypot(x, y) / R;
    const brg = head + Math.atan2(y, x);
    const lat2 = Math.asin(
      Math.sin(lat1) * Math.cos(d) + Math.cos(lat1) * Math.sin(d) * Math.cos(brg)
    );
    const lon2 =
      lon1 +
      Math.atan2(
        Math.sin(brg) * Math.sin(d) * Math.cos(lat1),
        Math.cos(d) - Math.sin(lat1) * Math.sin(lat2)
      );
    ring.push([(lon2 * 180) / Math.PI, (lat2 * 180) / Math.PI]);
  }
  return ring;
}

// Per-shape fill-opacity overrides (context-menu slider), persisted as one
// JSON object keyed by CoT uid: { "<uid>": 10..100 }.
const SHAPE_OPACITY_KEY = 'fttak.shapes.opacity';

function loadShapeOverrides() {
  try {
    const v = JSON.parse(localStorage.getItem(SHAPE_OPACITY_KEY));
    return v && typeof v === 'object' && !Array.isArray(v) ? v : {};
  } catch {
    return {};
  }
}

/**
 * Build GeoJSON features + centered label descriptors for shape frames.
 * Fill colour is the ARGB's RGB only — fill opacity is governed by the
 * priority chain per-shape override > settings default > 20%, regardless of
 * ATAK's alpha. Stroke keeps the full ARGB stroke colour. Missing colours
 * fall back to the affiliation colour; stale shapes dim like stale pins.
 *
 * fillPctFor(uid) resolves the effective fill percentage for a shape.
 */
function toShapeData(shapeFrames, fillPctFor) {
  const features = [];
  const labels = [];
  for (const f of shapeFrames) {
    const type = f.type ?? '';
    const stroke = argbToRgba(f.strokeColor) ?? affiliationColor(f.affiliation);
    const fill = argbToRgb(f.fillColor) ?? argbToRgb(f.strokeColor) ?? affiliationColor(f.affiliation);
    const dim = isStale(f.time) ? 0.55 : 1; // same dim factor as stale pins
    const fillOpacity = (fillPctFor(f.uid) / 100) * dim;

    let geometry = null;
    let center = null;
    if (
      type.startsWith('u-d-c-e') &&
      Number(f.ellipseMajor) > 0 &&
      Number(f.ellipseMinor) > 0 &&
      validPoint(f.lat, f.lon)
    ) {
      // ATAK quirk: u-d-c-e major/minor are FULL axis lengths (u-d-c-c's major
      // is the radius) — halve to semi-axes; angle = heading from true north.
      geometry = {
        type: 'Polygon',
        coordinates: [
          ellipseRing(
            Number(f.lat),
            Number(f.lon),
            Number(f.ellipseMajor) / 2,
            Number(f.ellipseMinor) / 2,
            Number(f.ellipseAngle) || 0
          ),
        ],
      };
      center = [Number(f.lon), Number(f.lat)];
    } else if (type.startsWith('u-d-c-c') && Number(f.circleRadius) > 0 && validPoint(f.lat, f.lon)) {
      geometry = {
        type: 'Polygon',
        coordinates: [circleRing(Number(f.lat), Number(f.lon), Number(f.circleRadius))],
      };
      center = [Number(f.lon), Number(f.lat)];
    } else {
      // Vertex list arrives as [lat, lon] pairs — flip to GeoJSON [lon, lat].
      const coords = f.points
        .filter((p) => Array.isArray(p) && validPoint(p[0], p[1]))
        .map((p) => [Number(p[1]), Number(p[0])]);
      if (coords.length < 2) continue;
      center = [
        coords.reduce((s, c) => s + c[0], 0) / coords.length,
        coords.reduce((s, c) => s + c[1], 0) / coords.length,
      ];
      // A multi-point u-d-f is a POLYGON only when it is closed; an open route
      // or polyline must stay a line. ATAK (and our BuildShape) mark a closed
      // shape two ways: a <fillColor> element and a repeated first vertex
      // (ring closure). An open route/line carries neither. Without this check
      // every 3+ point route was force-closed into a filled polygon.
      const isRoute = type.startsWith('b-m-r');
      const [fx, fy] = coords[0];
      const [lx, ly] = coords[coords.length - 1];
      const ringClosed = coords.length >= 3 && fx === lx && fy === ly;
      const isClosed = f.fillColor != null || ringClosed;
      if (!isRoute && isClosed && coords.length >= 3) {
        const ring = coords.slice();
        if (!ringClosed) ring.push([fx, fy]); // close the ring
        geometry = { type: 'Polygon', coordinates: [ring] };
      } else {
        geometry = { type: 'LineString', coordinates: coords };
      }
    }

    features.push({
      type: 'Feature',
      geometry,
      properties: {
        uid: f.uid,
        label: f.callsign || f.uid,
        fill,
        fillOpacity,
        stroke,
        strokeOpacity: dim,
      },
    });
    labels.push({
      id: `s:${f.uid}`,
      uid: f.uid,
      lat: center[1],
      lon: center[0],
      kind: 'shape',
      color: stroke,
      label: f.callsign || f.uid,
      stale: isStale(f.time),
      detail: null,
    });
  }
  return { fc: { type: 'FeatureCollection', features }, labels };
}

const SHAPE_SOURCE = 'tak-shapes';

/** Create the shape source + fill/line layers once per map (idempotent). */
function ensureShapeLayers(map) {
  if (map.getSource(SHAPE_SOURCE)) return;
  map.addSource(SHAPE_SOURCE, {
    type: 'geojson',
    data: { type: 'FeatureCollection', features: [] },
  });
  // Appended above the base rasters; the icon overlay is DOM (maplibregl.Marker
  // elements) and therefore always renders above these canvas layers.
  map.addLayer({
    id: 'tak-shapes-fill',
    type: 'fill',
    source: SHAPE_SOURCE,
    filter: ['==', ['geometry-type'], 'Polygon'],
    paint: {
      'fill-color': ['get', 'fill'],
      'fill-opacity': ['get', 'fillOpacity'],
    },
  });
  map.addLayer({
    id: 'tak-shapes-line',
    type: 'line',
    source: SHAPE_SOURCE,
    layout: { 'line-join': 'round', 'line-cap': 'round' },
    paint: {
      'line-color': ['get', 'stroke'],
      'line-width': 2,
      'line-opacity': ['get', 'strokeOpacity'],
    },
  });
}

// ---------- High-volume track layer (GPU) ----------

// Dense automated feeds — aircraft (air dimension) and vessels (surface/sea) —
// render on a MapLibre GL layer instead of DOM markers. A thousand ADS-B/AIS
// tracks as DOM elements repositioned every frame janks the main thread; on the
// GPU they're effectively free. EUDs and operator-placed markers (few, and
// interactive) keep the DOM-marker path.
const TRACK_SOURCE = 'tak-tracks';

// Level-of-detail threshold. Below this zoom the viewport covers so much ground
// that individual glyphs/stems are unreadable anyway, so ALL feed tracks (air
// included, glyph icons included) ride the cheap GPU dot layer, and
// non-critical DOM pins are suppressed past a budget. Hardcoded (not a setting)
// because the GL layer filter below bakes the value in at layer creation.
const LOD_ZOOM = 8;

// Global DOM-marker budget. The zoom LOD and the km viewport cull bound
// nothing at mid zoom: 4k+ AIS vessels above LOD_ZOOM are each a glyph DOM
// marker repositioned every frame and the main thread crawls. Past this cap
// the reconcile enters "overflow mode" and spends the budget by nearness to
// the viewport centre: critical pins (CasEvac/alert) always render, non-track
// pins fill next (farthest dropped), and feed tracks fill what remains — only
// tracks that don't fit demote to the GPU dot layer, so a sparse zoomed-in
// view keeps its few local glyphs even when the global count is huge.
// Hardcoded rather than a Map-Settings slider: the value is a renderer-cost
// ceiling, not an operator preference — a slider would just be a footgun.
const MAX_DOM_PINS = 400;

// 3D-model instance budget (3D/3D+ modes). Matrix rebuilds for a few thousand
// instances are cheap, but unbounded fleets are not — past this cap the
// nearest tracks keep their models and the remainder demotes to GPU dots,
// exactly like the MAX_DOM_PINS overflow. Hardcoded for the same reason.
const MAX_MODELS = 2000;

// Multi-select ceiling. Box/lasso also sweeps the GPU track layer now, so one
// drag over a fleet can net thousands of dots — and every bulk action
// (Broadcast / Send / Delete / Add-to-mission) issues one request per uid.
// Cap the merged hit set so a fat-fingered box can't queue thousands of
// sequential fetches; the select bar shows a "capped" hint when this bites.
const MAX_SELECTION = 500;

// The dot layer's static filter: below LOD_ZOOM everything is a dot; above it
// only icon==='dot' frames render (glyph frames are DOM pins). Kept as a const
// because overflow mode clears the filter (setFilter null) to push glyph
// tracks onto the GPU at any zoom, then restores this exact expression.
const DOT_LAYER_FILTER = [
  'any',
  ['<', ['zoom'], LOD_ZOOM],
  ['==', ['coalesce', ['get', 'icon'], 'dot'], 'dot'],
  // Frames rendered as 3D models must stay IN the layer — their dot goes
  // invisible via circle-opacity, but queryRenderedFeatures (box/lasso
  // selection) only sees features the filter lets through.
  ['==', ['coalesce', ['get', 'modeled'], 0], 1],
];

/** True for air/sea atoms — the feed-driven, high-cardinality CoT. */
function isTrackFrame(f) {
  return /^a-.-[AS]/.test(String(f?.type ?? ''));
}

/** Valid aircraft HAE, metres: rejects the 9999999 CoT "no value" sentinel and
 *  implausible junk. Shared by the model altitude (airAlt in the reconcile) and
 *  the GL label readout so the altitude label appears for exactly the
 *  altitudes the 3D model honours (including on-ground 0 m / slightly
 *  below-ellipsoid fixes). */
function isValidHae(hae) {
  return Number.isFinite(hae) && hae > -500 && hae < 30000;
}

/** Build the track source's GeoJSON (one Point feature per track).
 *  modeledUids marks frames rendered as 3D models: they keep their feature
 *  (labels + picking live here) but the dot itself goes invisible via the
 *  'modeled' property's circle-opacity case. */
// Deterministic per-UID priority for GL label collision (symbol-sort-key).
// trackData.features is rebuilt from scratch on every poll, so without a
// stable key the GL collision index falls back to array position — which
// shifts as tracks update/reorder, making different labels win/lose each
// redraw (the reported "labels are unstable" flicker). A hash keyed only on
// uid stays fixed across rebuilds, so the same labels consistently win.
function hashUidPriority(uid) {
  let h = 0;
  const s = String(uid);
  for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0;
  return Math.abs(h) % 1000;
}

function toTrackData(trackFrames, includeGlyphs = false, modeledUids = null) {
  const features = [];
  for (const f of trackFrames ?? []) {
    if (!validPoint(f.lat, f.lon)) continue;
    const modeled = modeledUids?.has(f.uid) === true;
    // Any non-dot icon (vessel/aircraft/symbol) is drawn as a DOM marker — never
    // also as a GPU dot, so picking an icon never leaves a dot behind it.
    // Exceptions: below LOD_ZOOM (includeGlyphs) those frames ARE the GPU dots —
    // the layer filter still hides them once zoomed back past the threshold —
    // and modeled frames always keep their (invisible) feature.
    if (!includeGlyphs && !modeled && f.icon && f.icon !== 'dot') continue;
    const air = /^a-.-A/.test(String(f.type ?? ''));
    let label = f.callsign || f.uid;
    // Modeled air tracks lost their DOM pin's altitude readout — keep it on
    // the GL label instead (same validity predicate as the model altitude).
    const hae = Number(f.hae);
    if (modeled && air && isValidHae(hae)) {
      label = `${label}  ${altitudeFt(hae).toLocaleString()}ft`;
    }
    features.push({
      type: 'Feature',
      geometry: { type: 'Point', coordinates: [Number(f.lon), Number(f.lat)] },
      properties: {
        uid: f.uid,
        label,
        // Stale feed contacts (no update in 5 min) go standby-grey, same rule
        // and colour as the DOM-pin and 3D-model paths — a dead ADS-B/AIS
        // track must not keep reading as live just because it's a GPU dot.
        color: isStale(f.time) ? STANDBY_COLOR : (f.iconColor || affiliationColor(f.affiliation)),
        air: air ? 1 : 0,
        icon: f.icon || 'dot',
        modeled: modeled ? 1 : 0,
        priority: hashUidPriority(f.uid),
      },
    });
  }
  return { type: 'FeatureCollection', features };
}

/** User object-size factor from Map settings (markerSize percent, 50–200). */
function markerSizeFactor() {
  return Math.min(2, Math.max(0.5, (Number(getSettings().markerSize) || 100) / 100));
}

/** User label-size factor from Map settings (labelSize percent, 50–200). */
function labelSizeFactor() {
  return Math.min(2, Math.max(0.5, (Number(getSettings().labelSize) || 100) / 100));
}

/** Zoom-based DOM-pin shrink: full size at z≥13, down to a 35% floor. */
function zoomMarkerScale(z) {
  return Math.max(0.35, Math.min(1, (z - 5) / 8));
}

/** GPU dot radius: the zoom interpolation scaled by the object-size factor. */
function trackDotRadius(factor) {
  return ['interpolate', ['linear'], ['zoom'], 3, 2.5 * factor, 10, 5 * factor, 14, 7 * factor];
}

// Dark rounded "chip" behind a track label (flight-tracker style), 9-sliced
// so icon-text-fit can stretch it to whatever width the callsign+altitude
// text needs while keeping the corners crisp. Drawn once onto a canvas —
// no sprite asset to ship.
function registerLabelChipImage(map) {
  if (map.hasImage('tak-label-chip')) return;
  const w = 28;
  const h = 18;
  const r = 5;
  const canvas = document.createElement('canvas');
  canvas.width = w;
  canvas.height = h;
  const ctx = canvas.getContext('2d');
  // Same ink + alpha as the DOM .tak-marker__label pill (rgba(10,12,15,.78),
  // no border) so GPU track labels (aircraft/contacts) and DOM pin labels
  // (POIs/shapes) read as one label system instead of two competing styles.
  ctx.fillStyle = 'rgba(10, 12, 15, 0.78)';
  ctx.beginPath();
  ctx.moveTo(r, 0);
  ctx.lineTo(w - r, 0);
  ctx.arcTo(w, 0, w, r, r);
  ctx.lineTo(w, h - r);
  ctx.arcTo(w, h, w - r, h, r);
  ctx.lineTo(r, h);
  ctx.arcTo(0, h, 0, h - r, r);
  ctx.lineTo(0, r);
  ctx.arcTo(0, 0, r, 0, r);
  ctx.closePath();
  ctx.fill();
  map.addImage('tak-label-chip', ctx.getImageData(0, 0, w, h), {
    stretchX: [[r, w - r]],
    stretchY: [[r, h - r]],
    content: [r, r, w - r, h - r],
  });
}

/** Create the track source + circle/label layers once per map (idempotent). */
function ensureTrackLayers(map) {
  if (map.getSource(TRACK_SOURCE)) return;
  registerLabelChipImage(map);
  map.addSource(TRACK_SOURCE, {
    type: 'geojson',
    data: { type: 'FeatureCollection', features: [] },
  });
  map.addLayer({
    id: 'tak-tracks-dot',
    type: 'circle',
    source: TRACK_SOURCE,
    // GL-level guarantee: a frame with a non-dot icon NEVER renders a dot,
    // regardless of which JS path fed the source (live, poll, cache, replay).
    // Below LOD_ZOOM everything renders as a dot — glyph tracks are routed into
    // this source at low zoom (see the reconcile's lowLod split) because DOM
    // glyphs at that scale are unreadable and expensive.
    filter: DOT_LAYER_FILTER,
    paint: {
      'circle-radius': trackDotRadius(markerSizeFactor()),
      'circle-color': ['get', 'color'],
      'circle-stroke-color': '#0b0d10',
      'circle-stroke-width': 1,
      // Modeled frames (3D/3D+) keep their feature for labels + picking, but
      // the dot itself must vanish — opacity, NOT a filter: filtered features
      // disappear from queryRenderedFeatures and selection would break.
      'circle-opacity': ['case', ['==', ['coalesce', ['get', 'modeled'], 0], 1], 0, 0.9],
      'circle-stroke-opacity': ['case', ['==', ['coalesce', ['get', 'modeled'], 0], 1], 0, 1],
    },
  });
  map.addLayer({
    id: 'tak-tracks-label',
    type: 'symbol',
    source: TRACK_SOURCE,
    // Labels only when zoomed in, so dense feeds don't carpet the map. The
    // threshold is user-tunable (Map settings → Track labels from zoom); the
    // live value is applied via setLayerZoomRange in the settings effect.
    minzoom: Number(getSettings().trackLabelZoom) || 9,
    layout: {
      // Stable per-uid key (not array position, which reshuffles every poll)
      // so the same labels win collision placement across redraws instead of
      // flickering/jumping as the dense feed refreshes.
      'symbol-sort-key': ['get', 'priority'],
      'text-field': ['get', 'label'],
      'text-font': ['Noto Sans Regular'],
      'text-size': 10 * labelSizeFactor(),
      'text-offset': [0, 1.1],
      'text-anchor': 'top',
      'text-allow-overlap': false,
      'text-optional': true,
      // Dark pill behind the text (flight-tracker style) — stretches to fit
      // whatever the callsign+altitude string needs, corners stay crisp. Tight
      // padding matches the DOM .tak-marker__label pill (1px 5px).
      'icon-image': 'tak-label-chip',
      'icon-text-fit': 'both',
      'icon-text-fit-padding': [1, 5, 1, 5],
      'icon-allow-overlap': false,
      'icon-optional': true,
    },
    paint: {
      // Crisp white on the dark chip, with a THIN DARK outline for edge
      // legibility. (A same-colour white halo was tried for faux-bold but it
      // bled white-on-white and made the text unreadable — real bold needs a
      // Noto Sans Bold glyph stack, which isn't self-hosted yet.)
      'text-color': '#ffffff',
      'text-halo-color': 'rgba(8, 10, 13, 0.9)',
      'text-halo-width': 0.8,
      'text-halo-blur': 0,
    },
  });
}

// ---------- Point pins ----------

/** Flatten members + point markers into a uniform list of plottable pins.
 *  ctx carries emergency context: { alertUids, casevacByUid } so CasEvac and
 *  active-alert CoT render as distinct, manageable markers. */
/** Popup detail payload for an EUD member — shared by the DOM pin popup and
 *  the dot/model-layer click popup (modeled objects have no DOM pin). */
function memberDetail(m) {
  const color = isStale(m.lastSeen)
    ? STANDBY_COLOR
    : teamColor(m.teamName, m.affiliation ?? 'Friendly');
  return {
    callsign: m.callsign || m.uid,
    line1: `${m.teamName || 'NO TEAM'} · ${m.teamRole || 'TEAM MEMBER'}`,
    line2: m.platform || 'EUD',
    coord: coord(m.lastPoint?.lat, m.lastPoint?.lon),
    time: dateTime(m.lastSeen),
    color,
    aff: 'FRIENDLY',
  };
}

/** Popup detail payload for a generic CoT frame (feed track / operator
 *  marker) — shared by the DOM pin popup and the dot/model-layer click popup. */
function frameDetail(c) {
  return {
    callsign: c.callsign || c.uid,
    line1: c.type || '—',
    line2: c.teamName ? `${c.teamName} · ${c.teamRole || ''}` : '',
    coord: coord(c.lat, c.lon),
    time: dateTime(c.time),
    color: affiliationColor(c.affiliation),
    aff: affiliationLabel(c.affiliation),
  };
}

function toPins(members, pointFrames, ctx = {}) {
  const { alertUids, casevacByUid } = ctx;
  const pins = [];
  for (const m of members ?? []) {
    const lat = m.lastPoint?.lat;
    const lon = m.lastPoint?.lon;
    if (!validPoint(lat, lon)) continue;
    // EUDs render ATAK-style: a round dot in the member's TAK team colour
    // (not a 2525 symbol) with the contrast ring from the dot styling.
    // Team colour is reserved for live members — standby (stale) pins go
    // neutral grey (plus the usual dimming) until the device reports again.
    const stale = isStale(m.lastSeen);
    const color = stale ? STANDBY_COLOR : teamColor(m.teamName, m.affiliation ?? 'Friendly');
    pins.push({
      id: `m:${m.uid}`,
      uid: m.uid,
      type: m.type ?? null,
      lat: Number(lat),
      lon: Number(lon),
      kind: 'member',
      color,
      sidc: null,
      label: m.callsign || m.uid,
      stale,
      detail: memberDetail(m),
    });
  }
  for (const c of pointFrames ?? []) {
    if (!validPoint(c.lat, c.lon)) continue;

    // CasEvac — a distinct, unmistakable medevac marker.
    if (isCasevacType(c.type)) {
      const rec = casevacByUid?.get(c.uid);
      const urg = casevacUrgency(rec?.medevac);
      const title = rec?.title || c.callsign || 'CASEVAC';
      pins.push({
        id: `c:${c.uid}`,
        uid: c.uid,
        type: c.type,
        lat: Number(c.lat),
        lon: Number(c.lon),
        kind: 'casevac',
        color: EMERGENCY_RED,
        sidc: null,
        label: title,
        stale: isStale(c.time),
        detail: {
          callsign: title,
          line1: `MEDEVAC${urg.key !== 'unknown' ? ` · ${urg.label}` : ''}`,
          line2: rec?.medevac?.hlz_marking ? `HLZ: ${rec.medevac.hlz_marking}` : '',
          coord: coord(c.lat, c.lon),
          time: dateTime(c.time),
          color: EMERGENCY_RED,
          aff: 'MEDEVAC',
        },
      });
      continue;
    }

    // Emergency alert — render only while active (uid in the active set); a
    // cancelled/cleared alert's last frame is dropped.
    if (isAlertType(c.type)) {
      if (!alertUids || !alertUids.has(c.uid)) continue;
      const label = alertTypeLabel(c.type);
      pins.push({
        id: `c:${c.uid}`,
        uid: c.uid,
        type: c.type,
        lat: Number(c.lat),
        lon: Number(c.lon),
        kind: 'alert',
        color: EMERGENCY_RED,
        sidc: null,
        alert: true, // reuse the pulsing-red halo
        label,
        stale: false,
        detail: {
          callsign: c.callsign || c.uid,
          line1: label,
          line2: '',
          coord: coord(c.lat, c.lon),
          time: dateTime(c.time),
          color: EMERGENCY_RED,
          aff: 'EMERGENCY',
        },
      });
      continue;
    }

    // Video feed (b-i-v) — a camera-glyph pin. Watch/edit live in the
    // VideoTool; the context menu addresses it by uid over the window bus.
    if (String(c.type ?? '') === 'b-i-v') {
      pins.push({
        id: `c:${c.uid}`,
        uid: c.uid,
        type: c.type,
        lat: Number(c.lat),
        lon: Number(c.lon),
        kind: 'video',
        color: VIDEO_BLUE,
        sidc: null,
        icon: 'video',
        label: c.callsign || 'Video feed',
        stale: isStale(c.time),
        detail: {
          callsign: c.callsign || 'Video feed',
          line1: 'VIDEO FEED',
          line2: '',
          coord: coord(c.lat, c.lon),
          time: dateTime(c.time),
          color: VIDEO_BLUE,
          aff: 'VIDEO',
        },
      });
      continue;
    }

    pins.push({
      id: `c:${c.uid}`,
      uid: c.uid,
      type: c.type ?? null,
      lat: Number(c.lat),
      lon: Number(c.lon),
      kind: 'cot',
      // Feed icon colour override (AIS/ADS-B) wins over the affiliation colour.
      color: c.iconColor || affiliationColor(c.affiliation),
      // Atoms get 2525 symbols; frames with only an ATAK iconsetPath still use
      // the 2525 fallback (no iconset bitmap loading yet). Non-atoms keep dots.
      sidc: cotTypeToSidc(c.type),
      // Feed icon override (AIS/ADS-B 'Map icon' setting): dot | vessel | aircraft.
      icon: c.icon || null,
      // Air tracks (CoT dimension 'A') carry altitude: render an altitude stem
      // in 3D so planes sit above their ground point at their real height.
      air: isAirType(c.type),
      hae: Number(c.hae) || 0,
      label: c.callsign || c.type || c.uid,
      stale: isStale(c.time),
      detail: frameDetail(c),
    });
  }
  return pins;
}

// Feed icon SVGs (AIS/ADS-B 'Map icon' setting) — crisp Material-style glyphs
// that honour the pin colour (fill: currentColor). Unicode emoji (⛴/✈) rendered
// inconsistently across platforms ("weird"), so these are inline SVG instead.
// 'dot' is not here — it falls through to the normal coloured dot.
const FEED_SVG = {
  vessel:
    '<svg viewBox="0 0 24 24" width="22" height="22" fill="currentColor"><path d="M20 21c-1.39 0-2.78-.47-4-1.32-2.44 1.71-5.56 1.71-8 0C6.78 20.53 5.39 21 4 21H2v2h2c1.38 0 2.74-.35 4-.99 2.52 1.29 5.48 1.29 8 0 1.26.65 2.62.99 4 .99h2v-2h-2zM3.95 19H4c1.6 0 3.02-.88 4-2 .98 1.12 2.4 2 4 2s3.02-.88 4-2c.98 1.12 2.4 2 4 2h.05l1.89-6.68c.08-.26.06-.54-.06-.78s-.34-.42-.6-.5L20 10.62V6c0-1.1-.9-2-2-2h-3V1H9v3H6c-1.1 0-2 .9-2 2v4.62l-1.29.42c-.26.08-.48.26-.6.5s-.15.52-.06.78L3.95 19zM6 6h12v3.97L12 8 6 9.97V6z"/></svg>',
  aircraft:
    '<svg viewBox="0 0 24 24" width="20" height="20" fill="currentColor"><path d="M21 16v-2l-8-5V3.5c0-.83-.67-1.5-1.5-1.5S10 2.67 10 3.5V9l-8 5v2l8-2.5V19l-2 1.5V22l3.5-1 3.5 1v-1.5L13 19v-5.5l8 2.5z"/></svg>',
  video:
    '<svg viewBox="0 0 24 24" width="22" height="22" fill="currentColor"><path d="M17 10.5V7c0-.55-.45-1-1-1H4c-.55 0-1 .45-1 1v10c0 .55.45 1 1 1h12c.55 0 1-.45 1-1v-3.5l4 4v-11l-4 4z"/></svg>',
  // CoT gateway presence marker — a broadcast antenna/tower, tinted to the pin
  // colour (green online / grey offline) by the fticon color.
  antenna:
    '<svg viewBox="0 0 24 24" width="22" height="22" fill="currentColor"><path d="M12 4a2 2 0 0 0-1 3.73L7 21h2l.9-3h4.2l.9 3h2L13 7.73A2 2 0 0 0 12 4zm-1.5 12L12 11l1.5 5h-3z"/><path d="M5.6 5.6 4.2 4.2a11 11 0 0 0 0 15.6l1.4-1.4a9 9 0 0 1 0-12.8zm12.8 0a9 9 0 0 1 0 12.8l1.4 1.4a11 11 0 0 0 0-15.6l-1.4 1.4z"/></svg>',
};

function buildMarkerEl(pin) {
  const el = document.createElement('div');
  // Feed icon override: 'vessel'/'aircraft' draw an SVG glyph; 'symbol' (or no
  // override) draws the MIL-STD-2525 symbol; 'dot' draws a plain coloured dot.
  // So any non-dot icon suppresses the plain dot.
  const glyph = pin.icon ? FEED_SVG[pin.icon] : null; // vessel/aircraft only
  const wantSym = (!pin.icon || pin.icon === 'symbol') && pin.kind !== 'shape' && pin.sidc;
  const icon = !glyph && wantSym ? sidcIcon(pin.sidc) : null;

  const alertCls = pin.alert ? ' tak-marker--alert' : '';

  if (pin.kind === 'shape') {
    // Centered shape callsign — label only, the geometry lives in GL layers.
    el.className = `tak-marker tak-marker--shape${pin.stale ? ' tak-marker--stale' : ''}${alertCls}`;
    const label = document.createElement('div');
    label.className = 'tak-marker__label tak-marker__label--shape';
    label.textContent = pin.label;
    el.append(label);
    return el;
  }

  // CasEvac / alert — a bold emergency glyph rather than a plain dot.
  if (pin.kind === 'casevac' || pin.kind === 'alert') {
    el.className = `tak-marker tak-marker--${pin.kind}${pin.stale ? ' tak-marker--stale' : ''}${alertCls}`;
    const glyph = document.createElement('div');
    glyph.className = `tak-marker__emergency tak-marker__emergency--${pin.kind}`;
    glyph.textContent = pin.kind === 'casevac' ? '✚' : '⚠';
    const label = document.createElement('div');
    label.className = 'tak-marker__label';
    label.textContent = pin.label;
    el.append(glyph, label);
    return el;
  }

  const airCls = pin.air ? ' tak-marker--air' : '';
  el.className = `tak-marker tak-marker--${pin.kind}${pin.stale ? ' tak-marker--stale' : ''}${icon ? ' tak-marker--sym' : ''}${alertCls}${airCls}`;

  // Air track: a vertical stem from the ground point up to the lifted icon,
  // plus a ground shadow — the ATAK-style altitude leader line. Heights are
  // driven by --lift (set live from altitude + pitch), so it collapses flat in
  // 2D and grows as you tilt. Appended first so the icon paints on top.
  if (pin.air) {
    const shadow = document.createElement('div');
    shadow.className = 'tak-marker__ground';
    const stem = document.createElement('div');
    stem.className = 'tak-marker__stem';
    el.append(shadow, stem);
  }

  if (glyph) {
    // Feed glyph (vessel/aircraft) — an inline SVG tinted to the pin colour;
    // uses the dot class so the zoom-scale + air-lift transforms still apply.
    const g = document.createElement('div');
    g.className = 'tak-marker__feedglyph'; // NO __dot class — nothing circle-shaped to leak through
    g.style.color = pin.color;
    g.innerHTML = glyph;
    el.append(g);
  } else if (icon) {
    el.style.width = `${icon.width}px`;
    el.style.height = `${icon.height}px`;
    const img = document.createElement('img');
    img.className = 'tak-marker__sym';
    img.src = icon.url;
    img.width = icon.width;
    img.height = icon.height;
    img.alt = '';
    img.draggable = false;
    el.append(img);
  } else {
    const dot = document.createElement('div');
    dot.className = 'tak-marker__dot';
    dot.style.background = pin.color;
    el.append(dot);
  }
  const label = document.createElement('div');
  label.className = 'tak-marker__label';
  // Air tracks append their altitude (ft) so the leader line reads like ATAK.
  label.textContent = pin.air && pin.hae ? `${pin.label}  ${altitudeFt(pin.hae).toLocaleString()}ft` : pin.label;
  el.append(label);
  return el;
}

/**
 * What a pin looks like on screen — compared between reconciles so marker DOM
 * (and popup HTML) is only rebuilt when something visible actually changed.
 * Rebuilding every tick was the source of the reported screen flicker.
 */
function pinSignature(pin) {
  // ONLY fields that change the pin's visual element belong here. `pin.detail`
  // (callsign popup: coord + time) changes on every position update, so
  // including it rebuilt the icon's DOM on every move — a constant flicker with
  // a live feed. Detail is refreshed on the popup separately, without a rebuild.
  return JSON.stringify([pin.kind, pin.color, pin.sidc ?? null, pin.icon ?? null, pin.label, pin.stale, pin.alert ?? false]);
}

function popupHtml(d) {
  const esc = (s) =>
    String(s ?? '').replace(/[&<>"]/g, (ch) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[ch]));
  return `
    <div class="map-popup">
      <div class="map-popup__head">
        <span class="map-popup__dot" style="background:${esc(d.color)}"></span>
        <span class="map-popup__name">${esc(d.callsign)}</span>
      </div>
      <div class="map-popup__aff" style="color:${esc(d.color)}">${esc(d.aff)}</div>
      <div class="map-popup__line">${esc(d.line1)}</div>
      ${d.line2 ? `<div class="map-popup__line">${esc(d.line2)}</div>` : ''}
      <div class="map-popup__kv"><span>POS</span><b>${esc(d.coord)}</b></div>
      <div class="map-popup__kv"><span>TIME</span><b>${esc(d.time)}</b></div>
    </div>`;
}

// The inline marker form, floated at the click position and keyed by the
// draft so each open starts clean. Two modes, same surface:
//   create (no draft.uid): POST /api/markers at draft.lat/lon.
//   edit   (draft.uid):    PUT /api/markers/{uid} — name always sent, type
//                          only when the select moved off its pre-filled
//                          value (so longer atoms stay unchanged unless the
//                          operator explicitly re-affiliates the marker).
function MarkerForm({ draft, onClose, onDone }) {
  const editing = Boolean(draft.uid);
  const initialType = draft.type ?? 'a-u-G';
  const [name, setName] = useState(draft.name ?? '');
  const [type, setType] = useState(initialType);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(null);

  const submit = async (e) => {
    e.preventDefault();
    const trimmed = name.trim();
    if (!trimmed || busy) return;
    setBusy(true);
    setError(null);
    const res = editing
      ? await updateMarker(draft.uid, {
          name: trimmed,
          ...(type !== initialType ? { type } : {}),
        })
      : await createMarker({ lat: draft.lat, lon: draft.lon, type, name: trimmed });
    setBusy(false);
    if (res.ok) onDone();
    else {
      setError(
        res.body?.error ||
          (editing ? 'Update failed — check the link and try again.' : 'Placement failed — check the link and try again.')
      );
    }
  };

  return (
    <form className="marker-form" style={{ left: draft.x, top: draft.y }} onSubmit={submit}>
      <div className="marker-form__title">{editing ? 'Edit Marker' : 'New Marker'}</div>
      <div className="marker-form__coord">{coord(draft.lat, draft.lon)}</div>
      <Field label="Name" value={name} onChange={setName} placeholder="Callsign" autoFocus maxLength={64} />
      <SelectField label="Affiliation" value={type} onChange={setType} options={MARKER_TYPES} />
      {error && <div className="form-feedback form-feedback--error">{error}</div>}
      <div className="marker-form__actions">
        <button type="submit" className="btn btn--sm" disabled={busy || !name.trim()}>
          {busy ? (editing ? 'Saving' : 'Placing') : editing ? 'Save' : 'Place'}
        </button>
        <button type="button" className="btn btn--ghost btn--sm" onClick={onClose}>
          Cancel
        </button>
      </div>
    </form>
  );
}

const DTED_LEVELS = [
  { value: '', label: 'None' },
  { value: '0', label: 'DTED0 — ~1 km posts' },
  { value: '1', label: 'DTED1 — ~100 m posts' },
  { value: '2', label: 'DTED2 — ~30 m posts' },
];

// The Layers-panel "Download new area" flow: after the admin drags a box, this
// dialog picks source/zooms, shows the server's tile estimate, and queues the
// download (it lands in Admin → Offline Maps, and in the Layers panel when done).
// Adding DTED and/or a 3D-buildings package turns it into a multi-layer composite
// build (same as Admin → Offline Maps) instead of a plain raster tile download.
function AreaDownloadForm({ area, defaultSource, onClose }) {
  const [name, setName] = useState('');
  const [sources, setSources] = useState([]);
  const [source, setSource] = useState(defaultSource || 'osm');
  const [minZoom, setMinZoom] = useState('10');
  const [maxZoom, setMaxZoom] = useState('14');
  const [estimate, setEstimate] = useState(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(null);
  const [queued, setQueued] = useState(null);
  const [dtedLevel, setDtedLevel] = useState('');
  const [buildingsPkg, setBuildingsPkg] = useState('');
  const [pkgs3d, setPkgs3d] = useState([]);
  const [overlays, setOverlays] = useState([]);
  const [overlayIds, setOverlayIds] = useState([]);
  const [teams, setTeams] = useState([]);
  const [groupSel, setGroupSel] = useState([]);
  const [missions, setMissions] = useState([]);
  const [delivery, setDelivery] = useState('none');
  const [mission, setMission] = useState('');
  // Any layer beyond base tiles, an RBAC scope, or an ATAK delivery makes this a
  // multi-layer composite build (same as Admin → Offline Maps).
  const useCompose = dtedLevel !== '' || buildingsPkg !== '' || overlayIds.length > 0
    || delivery !== 'none' || groupSel.length > 0;
  const toggleId = (setter, id) => setter((xs) => (xs.includes(id) ? xs.filter((x) => x !== id) : [...xs, id]));

  useEffect(() => {
    getOfflineMaps().then((r) => {
      if (r?.sources) setSources(r.sources);
    });
    getMapPackages3d().then((r) => { if (Array.isArray(r)) setPkgs3d(r); });
    getImageOverlays().then((r) => { if (Array.isArray(r)) setOverlays(r); });
    getTeams().then((r) => { if (Array.isArray(r)) setTeams(r); });
    getMissions().then((r) => { if (Array.isArray(r)) setMissions(r); });
  }, []);

  const body = () => ({
    name: name.trim() || 'Offline area',
    source,
    minZoom: Number(minZoom),
    maxZoom: Number(maxZoom),
    minLat: area.minLat,
    minLon: area.minLon,
    maxLat: area.maxLat,
    maxLon: area.maxLon,
  });

  // Composite request (tiles + DTED + 3D buildings) for the compose endpoints.
  const composeBody = () => ({
    name: name.trim() || 'Offline area',
    minLat: area.minLat,
    minLon: area.minLon,
    maxLat: area.maxLat,
    maxLon: area.maxLon,
    tiles: { source, minZoom: Number(minZoom), maxZoom: Number(maxZoom) },
    dtedLevel: dtedLevel === '' ? undefined : Number(dtedLevel),
    buildingsPackage: buildingsPkg || undefined,
    overlayIds: overlayIds.length ? overlayIds : undefined,
    groups: groupSel.length ? groupSel : undefined,
    delivery,
    mission: delivery === 'mission' ? (mission || undefined) : undefined,
  });

  useEffect(() => {
    let gone = false;
    if (!Number.isFinite(Number(minZoom)) || !Number.isFinite(Number(maxZoom))) return undefined;
    const p = useCompose ? estimateOfflinePackage(composeBody()) : estimateOfflineMap(body());
    p.then((r) => {
      if (!gone) setEstimate(r.ok ? r.body : null);
    });
    return () => {
      gone = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [source, minZoom, maxZoom, dtedLevel, buildingsPkg, overlayIds, groupSel, delivery, mission]);

  const submit = async (e) => {
    e.preventDefault();
    if (busy) return;
    setBusy(true);
    setError(null);
    const res = useCompose ? await composeOfflinePackage(composeBody()) : await createOfflineMap(body());
    setBusy(false);
    if (res.ok) setQueued(res.body);
    else setError(res.body?.error || 'Could not queue the download.');
  };

  return (
    <form
      className="marker-form"
      style={{ left: '50%', top: 96, transform: 'translateX(-50%)' }}
      onSubmit={submit}
    >
      <div className="marker-form__title">Download Offline Map</div>
      <div className="marker-form__coord">
        {area.minLat.toFixed(3)}, {area.minLon.toFixed(3)} → {area.maxLat.toFixed(3)}, {area.maxLon.toFixed(3)}
      </div>
      {queued ? (
        <>
          <div className="form-feedback form-feedback--ok">
            Queued “{queued.name}”{queued.tilesTotal ? ` (${queued.tilesTotal.toLocaleString()} tiles)` : ''}. Track it in Admin → Offline Maps
            {delivery === 'mission' ? ` → mission ${mission} when done.`
              : delivery === 'package' ? ' → data package when done.'
                : '; once done it appears here under Layers → Offline maps.'}
          </div>
          <div className="marker-form__actions">
            <button type="button" className="btn btn--sm" onClick={onClose}>
              Close
            </button>
          </div>
        </>
      ) : (
        <>
          <Field label="Name" value={name} onChange={setName} placeholder="AO name" autoFocus maxLength={64} />
          <SelectField
            label="Map source"
            value={source}
            onChange={setSource}
            options={sources.length
              ? sources.map((s) => ({ value: s.id, label: `${s.label} (max z${s.maxZoom})` }))
              : [{ value: 'osm', label: 'OpenStreetMap' }]}
          />
          <Field label="Min zoom" value={minZoom} onChange={setMinZoom} />
          <Field label="Max zoom" value={maxZoom} onChange={setMaxZoom} />
          <SelectField label="DTED elevation" value={dtedLevel} onChange={setDtedLevel} options={DTED_LEVELS} />
          <SelectField
            label="3D buildings"
            value={buildingsPkg}
            onChange={setBuildingsPkg}
            options={[{ value: '', label: pkgs3d.length ? 'None' : 'None (build one in Map Studio)' },
              ...pkgs3d.map((p) => ({ value: p.name, label: p.name }))]}
          />
          {overlays.length > 0 && (
            <div className="field">
              <span className="field__label">Image overlays</span>
              <div style={{ display: 'flex', flexDirection: 'column', gap: 4, paddingTop: 2 }}>
                {overlays.map((o) => (
                  <label key={o.id} style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer' }}>
                    <input type="checkbox" checked={overlayIds.includes(o.id)} onChange={() => toggleId(setOverlayIds, o.id)} />
                    {o.name}
                  </label>
                ))}
              </div>
            </div>
          )}
          {teams.length > 0 && (
            <div className="field">
              <span className="field__label">Groups (RBAC scope)</span>
              <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 2 }}>
                {teams.map((g) => (
                  <label key={g.name} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, cursor: 'pointer' }}>
                    <input type="checkbox" checked={groupSel.includes(g.name)} onChange={() => toggleId(setGroupSel, g.name)} />
                    {g.name}
                  </label>
                ))}
              </div>
              <span className="marker-form__coord">{groupSel.length ? `Visible to: ${groupSel.join(', ')}` : 'Public — every device.'}</span>
            </div>
          )}
          <SelectField
            label="When finished (ATAK delivery)"
            value={delivery}
            onChange={setDelivery}
            options={[
              { value: 'none', label: '— build only (shows on Data Packages) —' },
              { value: 'package', label: 'Publish as a data package' },
              { value: 'mission', label: 'Add to a mission' },
            ]}
          />
          {delivery === 'mission' && (
            <SelectField
              label="Mission"
              value={mission}
              onChange={setMission}
              options={[{ value: '', label: '— select a mission —' },
                ...missions.map((m) => ({ value: m.name, label: m.name }))]}
            />
          )}
          {estimate && (
            <div className="marker-form__coord">
              ≈ {estimate.tiles.toLocaleString()} tiles · ~{Math.max(1, Math.round(estimate.approxMb))} MB
              {estimate.dtedTiles > 0 ? ` · ${estimate.dtedTiles} DTED` : ''}
              {estimate.tiles > estimate.maxTiles ? ' — over the cap, lower the zoom' : ''}
              {estimate.dtedTiles > estimate.maxDted ? ` — over the ${estimate.maxDted}-DTED cap, shrink the area` : ''}
            </div>
          )}
          {error && <div className="form-feedback form-feedback--error">{error}</div>}
          <div className="marker-form__actions">
            <button type="submit" className="btn btn--sm" disabled={busy || !name.trim()}>
              {busy ? 'Queuing' : 'Download'}
            </button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={onClose}>
              Cancel
            </button>
          </div>
        </>
      )}
    </form>
  );
}

export default function TakMap({
  members,
  markers,
  onReady,
  onDeleteMarker,
  missions,
  onMissionsChanged,
  hiddenUids,
  alertUids,
  casevacs,
  onDeleteCasevac,
  onCancelAlert,
}) {
  const containerRef = useRef(null);
  const mapRef = useRef(null);
  const markerMapRef = useRef(new Map());
  const loadedRef = useRef(false);
  const fittedRef = useRef(false);
  const shapeDataRef = useRef(null); // latest shape FeatureCollection
  const shapeJsonRef = useRef(''); // its serialised form, to skip no-op setData
  const trackDataRef = useRef(null); // latest GPU track FeatureCollection
  const trackJsonRef = useRef(''); // its serialised form, to skip no-op setData
  const baseCtrlRef = useRef(null); // BasemapControl instance (live default switch)
  const [failed, setFailed] = useState(false);
  // Flips true only once MapLibre has finished loading the style (the 'load'
  // event). The child map tools (draw/focus-area/elevation/video) call
  // addSource/addLayer in their setup effects WITHOUT a style-ready guard, so
  // they must not receive the map until the style is loaded — otherwise their
  // first ensure() runs against a not-yet-loaded style and throws "Style is
  // not done loading", which escapes to the error boundary ("Something went
  // wrong"). mapReady alone flips right after construction, before the style
  // load, so it can't gate the hand-off.
  const [styleLoaded, setStyleLoaded] = useState(false);
  const settings = useSettings();
  const confirm = useConfirm();

  // Add-marker mode: the toolbar arms it, the next map click opens the form.
  // The map's click handler is registered once, so it reads the mode via a ref.
  const [addMode, setAddMode] = useState(false);
  // One-shot marker relocate (pin menu → Move): next map click re-positions
  // the marker server-side; the pin updates via the normal frame round-trip.
  const [moveFor, setMoveFor] = useState(null); // { uid, label } | null
  const moveForRef = useRef(null);
  moveForRef.current = moveFor;
  // Click-to-place a CoT gateway (armed from the roster's 📍): the next map
  // click sets its location. Gives the crosshair + hint so it's obvious.
  const [placeGateway, setPlaceGateway] = useState(null); // { id, name } | null
  const placeGatewayRef = useRef(null);
  placeGatewayRef.current = placeGateway;
  // Flips true once the map instance is live, so rail children that need it
  // (the geofence/casevac draw tools) mount with a real map.
  const [mapReady, setMapReady] = useState(false);
  // Bumped on moveend so the reconcile re-runs viewport culling after pans/zooms.
  const [viewEpoch, setViewEpoch] = useState(0);
  // DOM pins suppressed by the low-zoom LOD budget — drives the "Zoom in to
  // load N more markers" chip. 0 whenever zoom >= LOD_ZOOM or under budget.
  const [lodSuppressed, setLodSuppressed] = useState(0);
  // Overflow mode (global DOM budget hit AND pins dropped or tracks demoted
  // to GPU dots) — drives the "Showing nearest {kept} of {total} markers"
  // chip. Null when under budget: nothing was dropped or demoted.
  const [overflowInfo, setOverflowInfo] = useState(null); // { kept, total } | null
  // Whether the dot layer's filter is currently cleared for overflow mode —
  // avoids a redundant setFilter per reconcile tick.
  const dotFilterClearedRef = useRef(false);
  const [draft, setDraft] = useState(null); // { id, lat, lon, x, y }
  const addModeRef = useRef(false);
  addModeRef.current = addMode;

  // Right-click context menu + per-shape fill-opacity overrides.
  const [menu, setMenu] = useState(null); // { kind:'map'|'pin'|'shape', x, y, ... }
  const [shapeOverrides, setShapeOverrides] = useState(loadShapeOverrides);
  const [sendOpen, setSendOpen] = useState(false); // "Send to…" contact list expanded
  const [missionOpen, setMissionOpen] = useState(false); // "Add to mission ›" list expanded
  const [sendState, setSendState] = useState(null); // { ok, label } action feedback
  // Multi-select: arm 'box' (drag a rectangle) or 'lasso' (freehand ring),
  // release computes the hit set; a floating bar offers bulk actions.
  const [selectMode, setSelectMode] = useState(null); // 'box' | 'lasso' | null
  const [selected, setSelected] = useState(() => new Set()); // pin uids
  const selectModeRef = useRef(null);
  const [bulkState, setBulkState] = useState(null); // transient feedback line

  // Layers drawer: closed unless the user left it open — remembered per browser.
  const [layersOpen, setLayersOpen] = useState(() => localStorage.getItem('fttak.map.layersOpen') === '1');
  const toggleLayers = (next) => {
    setLayersOpen((prev) => {
      const v = typeof next === 'boolean' ? next : !prev;
      try {
        localStorage.setItem('fttak.map.layersOpen', v ? '1' : '0');
      } catch {
        /* storage disabled */
      }
      return v;
    });
  };
  const [mapSources, setMapSources] = useState([]); // server map sources, for the panel
  const [overlays, setOverlays] = useState({}); // { [sourceId]: { on, opacity } }
  const [offlineLayers, setOfflineLayers] = useState([]); // server MBTiles, usable offline
  const [imageOverlays, setImageOverlays] = useState([]); // imported KMZ GroundOverlays
  const [terrainOn, setTerrainOn] = useState(() => savedView()?.terrain === true); // 3D terrain mode
  const [studioPackages, setStudioPackages] = useState([]); // Map Studio generated vector packages
  const [buildingsOn, setBuildingsOn] = useState(() => savedView()?.buildings === true);
  const [buildingsPkgs, setBuildingsPkgs] = useState(() => {
    const v = savedView();
    if (Array.isArray(v?.buildingsPkgs)) return v.buildingsPkgs;
    return v?.buildingsPkg ? [v.buildingsPkg] : []; // migrate old single-package setting
  });
  // AUTO: 3D buildings follow the view mode (on in 3D/3D+) and the viewport
  // (the package(s) covering what you're looking at). Manually toggling the
  // checkbox or a package flips to MANUAL — a sticky set that ignores pan/zoom.
  const [buildingsAuto, setBuildingsAuto] = useState(() => savedView()?.buildingsAuto ?? true);
  const appliedBuildingsRef = useRef([]); // last-applied name set (skip redundant re-adds)
  // View mode ('2d' | '3d' | '3dplus'): a saved view wins, else the
  // defaultMapMode map setting. The ref mirrors state for the once-registered
  // map handlers (TerrainControl, moveend persist, load restore).
  const [viewMode, setViewMode] = useState(() => {
    const saved = savedView();
    if (saved) return saved.mode;
    const d = getSettings().defaultMapMode;
    return MAP_MODES.includes(d) ? d : '2d';
  });
  const viewModeRef = useRef(viewMode);
  viewModeRef.current = viewMode;

  // AUTO 3D-buildings: keep the overlay synced to the view mode + viewport.
  // Off in 2D; on in 3D/3D+ with the package(s) whose bounds cover the current
  // view. Re-runs on mode change and every moveend (viewEpoch). MANUAL opts out.
  useEffect(() => {
    if (!buildingsAuto) return;
    const on = viewMode !== '2d' && studioPackages.length > 0;
    let names = [];
    if (on) {
      let covering = studioPackages;
      try {
        const b = mapRef.current?.getBounds?.();
        if (b) {
          const vp = [b.getWest(), b.getSouth(), b.getEast(), b.getNorth()];
          const hit = studioPackages.filter((p) => !p.bounds || bboxIntersects(p.bounds, vp));
          covering = hit.length ? hit : studioPackages;
        }
      } catch { /* map not ready */ }
      names = covering.map((p) => p.name);
    }
    if (sameNames(names, appliedBuildingsRef.current)) return; // no change — skip re-add
    appliedBuildingsRef.current = names;
    setBuildingsOn(on);
    setBuildingsPkgs(names);
    applyBuildings(mapRef.current, names);
  }, [buildingsAuto, viewMode, viewEpoch, studioPackages]);

  // Persist the 3D-buildings choice (mode, on/off, package set).
  useEffect(() => {
    try {
      const v = JSON.parse(localStorage.getItem(VIEW_KEY)) || {};
      localStorage.setItem(VIEW_KEY, JSON.stringify({ ...v, buildings: buildingsOn, buildingsPkgs, buildingsAuto }));
    } catch { /* storage disabled */ }
  }, [buildingsOn, buildingsPkgs, buildingsAuto]);

  // Re-assert the buildings overlay once the style is ready. On a hard refresh
  // the AUTO/restore path can call applyBuildings before the style finishes
  // loading; the style rebuild then drops the just-added source/layer. Keying on
  // styleLoaded re-adds it after the style settles so buildings survive refresh.
  useEffect(() => {
    if (!styleLoaded || !mapRef.current) return;
    appliedBuildingsRef.current = buildingsOn ? buildingsPkgs : [];
    applyBuildings(mapRef.current, buildingsOn ? buildingsPkgs : []);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [styleLoaded]);

  const modelLayerRef = useRef(null); // models3d.js handle, lazy-loaded on first 3D
  const modelJsonRef = useRef(''); // serialised instances, to skip no-op updates
  // Live data mirrors for the once-registered map click/contextmenu handlers:
  // modeled 3D objects and GPU dots have no DOM pin, so those handlers resolve
  // a dot-layer hit's uid against the current props through these refs.
  const membersPropRef = useRef(members);
  membersPropRef.current = members;
  const markersPropRef = useRef(markers);
  markersPropRef.current = markers;
  // Ground-elevation memo for the model lane: getElevationForLngLatZoom per
  // instance per reconcile tick is the hot path (up to MAX_MODELS calls every
  // 400 ms CoT batch / timeline scrub). Keyed by rounded lat/lon + tileZoom;
  // cleared when DEM tiles finish loading (elevations may have changed).
  const elevCacheRef = useRef(new Map());
  const [modelsReady, setModelsReady] = useState(false); // model layer attached
  // The one mode setter: terrain + pitch + persistence + announcement. Kept in
  // a ref (reassigned every render) so the once-created TerrainControl and the
  // map's load/terrain handlers always call the live closure.
  const setMapModeRef = useRef(null);
  setMapModeRef.current = (mode) => {
    if (!MAP_MODES.includes(mode) || mode === viewModeRef.current) return;
    const wasOn = viewModeRef.current !== '2d';
    const on = mode !== '2d';
    viewModeRef.current = mode; // callers before the re-render read the new mode
    setViewMode(mode);
    const m = mapRef.current;
    if (m && on !== wasOn) {
      applyTerrain(m, on);
      // Flat terrain reads as a plain map, so a tilt is what sells the 3D; drop
      // back to nadir when leaving it. Bearing is left untouched either way.
      m.easeTo({ pitch: on ? 60 : 0, duration: 500 });
    }
    // Persist now: 3D → 3D+ moves no camera, so moveend never fires for it.
    // The full pose is written (savedView rejects a camera-less entry).
    try {
      const v = JSON.parse(localStorage.getItem(VIEW_KEY)) || {};
      const c = m?.getCenter();
      const pose = c
        ? { lng: c.lng, lat: c.lat, zoom: m.getZoom(), bearing: m.getBearing(), pitch: m.getPitch() }
        : {};
      localStorage.setItem(VIEW_KEY, JSON.stringify({ ...v, ...pose, mode, terrain: on }));
    } catch { /* storage unavailable — mode stays session-local */ }
    window.dispatchEvent(new CustomEvent('fttak:mapmode', { detail: { mode } }));
  };

  // Data-package overlays: the roster's show-on-map toggle announces a
  // package's geolocated items on window; all shown packages share one teal
  // dot+label GeoJSON layer, keyed per package so toggles are independent.
  const pkgItemsRef = useRef(new Map()); // packageId -> { name, items }
  useEffect(() => {
    const onPkg = (ev) => {
      const { id, name, items } = ev.detail || {};
      if (!id) return;
      if (Array.isArray(items)) pkgItemsRef.current.set(id, { name, items });
      else pkgItemsRef.current.delete(id);
      const m = mapRef.current;
      if (!m) return;
      const features = [];
      for (const [pid, p] of pkgItemsRef.current) {
        for (const it of p.items) {
          if (!Number.isFinite(it.lat) || !Number.isFinite(it.lon)) continue;
          features.push({
            type: 'Feature',
            geometry: { type: 'Point', coordinates: [it.lon, it.lat] },
            properties: { name: it.name || '', pkg: p.name || pid },
          });
        }
      }
      const data = { type: 'FeatureCollection', features };
      try {
        if (!m.getSource('fttak-pkg-items')) {
          m.addSource('fttak-pkg-items', { type: 'geojson', data });
          m.addLayer({
            id: 'fttak-pkg-items-dot', type: 'circle', source: 'fttak-pkg-items',
            paint: {
              'circle-radius': 5, 'circle-color': '#35c3b0',
              'circle-stroke-color': '#0b1016', 'circle-stroke-width': 1.5,
            },
          });
          m.addLayer({
            id: 'fttak-pkg-items-label', type: 'symbol', source: 'fttak-pkg-items',
            layout: {
              'text-field': ['get', 'name'], 'text-size': 11,
              'text-offset': [0, 1.1], 'text-anchor': 'top',
              'text-font': ['Noto Sans Regular'], // self-hosted glyphs only
            },
            paint: { 'text-color': '#8ee6dc', 'text-halo-color': '#0b1016', 'text-halo-width': 1.2 },
          });
        } else {
          m.getSource('fttak-pkg-items').setData(data);
        }
      } catch { /* style mid-swap — the next toggle re-pushes */ }
    };
    window.addEventListener('fttak:package-overlay', onPkg);
    return () => window.removeEventListener('fttak:package-overlay', onPkg);
  }, []);

  // Imported image overlays are managed from several surfaces (the roster's
  // OVERLAYS tab, mission rows, the Layers panel here) — every mutation
  // announces itself on window so the raster repaints immediately no matter
  // where the change was made. detail: { id, patch:{enabled?,opacityPct?,name?} }
  // or { id, removed:true }. Handlers are idempotent, so a surface hearing its
  // own announcement back is harmless.
  useEffect(() => {
    const onOvl = (ev) => {
      const { id, patch, removed } = ev.detail || {};
      if (!id) return;
      const m = mapRef.current;
      if (removed) {
        try {
          if (m?.getLayer(`ovl-img-${id}`)) m.removeLayer(`ovl-img-${id}`);
          if (m?.getSource(`src-img-${id}`)) m.removeSource(`src-img-${id}`);
        } catch { /* already gone */ }
        setImageOverlays((prev) => prev.filter((x) => x.id !== id));
        setOverlays((prev) => {
          if (!(`img-${id}` in prev)) return prev;
          const next = { ...prev };
          delete next[`img-${id}`];
          return next;
        });
        return;
      }
      if (!patch) return;
      setImageOverlays((prev) => prev.map((x) => (x.id === id
        ? {
            ...x,
            ...(patch.name != null ? { name: patch.name } : {}),
            ...(patch.enabled != null ? { enabled: patch.enabled } : {}),
            ...(patch.opacityPct != null ? { opacityPct: patch.opacityPct } : {}),
          }
        : x)));
      setOverlays((prev) => {
        const cur = prev[`img-${id}`];
        if (!cur) return prev;
        const next = { ...cur };
        if (patch.enabled != null) next.on = !!patch.enabled;
        if (patch.opacityPct != null) next.opacity = patch.opacityPct;
        try {
          m?.setLayoutProperty(`ovl-img-${id}`, 'visibility', next.on ? 'visible' : 'none');
          m?.setPaintProperty(`ovl-img-${id}`, 'raster-opacity', next.opacity / 100);
        } catch { /* layer missing — state still tracks intent */ }
        return { ...prev, [`img-${id}`]: next };
      });
    };
    window.addEventListener('fttak:overlays-changed', onOvl);
    return () => window.removeEventListener('fttak:overlays-changed', onOvl);
  }, []);
  const [viewBounds, setViewBounds] = useState(null); // viewport + render margin
  const [isAdminUser, setIsAdminUser] = useState(false);
  const [areaDraft, setAreaDraft] = useState(null); // bbox picked with the download-area tool
  const [areaSource, setAreaSource] = useState(null); // source preselected when the area tool was armed (e.g. 'terrarium' for terrain)
  const [activeBase, setActiveBase] = useState(savedBase()); // selected layer id
  const menuElRef = useRef(null);
  const openMenuRef = useRef(null); // map-level opener (map/shape targets)
  const pinMenuRef = useRef(null); // pin-element opener (reads live pin data)
  const applyAltitudeRef = useRef(null); // lift air tracks after a reconcile

  const openMenu = (m) => {
    setSendOpen(false);
    setMissionOpen(false);
    setSendState(null);
    setMenu(m);
  };

  /** Clamp a menu anchor so the panel stays inside the map viewport (the
   *  layered menu — object section + map section — can reach ~440px tall;
   *  .map-menu also carries a max-height + scroll as the backstop). */
  const clampMenu = (m) => {
    const box = mapRef.current?.getContainer();
    if (!box) return m;
    return {
      ...m,
      x: Math.min(Math.max(m.x, 8), Math.max(8, box.clientWidth - 212)),
      y: Math.min(Math.max(m.y, 8), Math.max(8, box.clientHeight - (m.object ? 440 : 230))),
    };
  };
  // Menu payload is layered: { x, y, lat, lon, object } — lat/lon are always
  // the clicked map location (so the generic "Add marker here" / "Copy
  // coordinates" section is available everywhere), object is the hit pin or
  // shape (topmost) or null on empty map.
  openMenuRef.current = (m) => openMenu(clampMenu(m));
  pinMenuRef.current = (id, ev) => {
    const entry = markerMapRef.current.get(id);
    const map = mapRef.current;
    if (!entry?.pin || !map) return;
    const p = entry.pin;
    const rect = map.getContainer().getBoundingClientRect();
    const pos = { x: ev.clientX - rect.left, y: ev.clientY - rect.top };
    const ll = map.unproject([pos.x, pos.y]); // the actual clicked spot
    let object;
    if (p.kind === 'shape') {
      object = { kind: 'shape', uid: p.uid, label: p.label };
    } else if (p.kind === 'casevac' || p.kind === 'alert' || p.kind === 'video') {
      object = { kind: p.kind, uid: p.uid, label: p.label, lat: p.lat, lon: p.lon };
    } else {
      // Never offer edit/delete on live EUD self-position pins: roster
      // members (kind 'member') and presence-typed atoms.
      const isEud = p.kind === 'member' || String(p.type ?? '').startsWith('a-f-G-U');
      object = {
        kind: 'pin',
        uid: p.uid,
        label: p.label,
        type: p.type,
        lat: p.lat,
        lon: p.lon,
        deletable: !isEud,
      };
    }
    openMenu(clampMenu({ ...pos, lat: ll.lat, lon: ll.lng, object }));
  };

  // Create the map once. WebGL can be unavailable (headless, blocked GPU, old
  // browser) — a failure here must not blank the whole operator view, so fall
  // back to a notice and keep the roster/comms usable.
  useEffect(() => {
    let map;
    const view = savedView();
    // A restored camera wins over the one-time auto-fit to fielded positions.
    if (view) fittedRef.current = true;
    try {
      map = new maplibregl.Map({
        container: containerRef.current,
        style: buildStyle(savedBase()),
        center: view ? [view.lng, view.lat] : DEFAULT_CENTER,
        zoom: view ? view.zoom : DEFAULT_ZOOM,
        bearing: view ? view.bearing : 0,
        pitch: view ? view.pitch : 0,
        attributionControl: { compact: true },
        // The server's tile proxy sits behind the API auth gate — attach the
        // bearer token to its requests (and only its requests).
        transformRequest: (url) => {
          // '/api/mapstudio/' (vector building tiles) is behind the tile-token
          // gate — the web console authenticates with its bearer instead of the
          // ?key device token, so the operator map keeps rendering when tiles are
          // locked.
          if (url.includes('/api/tiles/') || url.includes('/api/offlinemaps/')
              || url.includes('/api/overlays/') || url.includes('/api/mapstudio/')) {
            const token = getToken();
            if (token) return { url, headers: { Authorization: `Bearer ${token}` } };
          }
          return undefined;
        },
      });
    } catch (err) {
      console.error('MapLibre init failed', err);
      setFailed(true);
      return undefined;
    }
    map.on('error', () => {}); // swallow transient raster tile errors
    // Top-left maplibre stack, aligned to one gutter: the compact basemap
    // switcher, then the zoom/compass cluster, then the 2D/3D toggle — a single
    // tidy column under the LIVE chip. The action icons sit just to its right.
    const baseCtrl = new BasemapControl(savedBase());
    map.addControl(baseCtrl, 'top-left');
    baseCtrlRef.current = baseCtrl;
    map.addControl(
      new maplibregl.NavigationControl({ showCompass: true, visualizePitch: true }),
      'top-left'
    );
    map.addControl(
      new TerrainControl({
        getMode: () => viewModeRef.current,
        setMode: (m) => setMapModeRef.current?.(m),
      }),
      'top-left'
    );

    // Scale bar (bottom-left). Clicking it cycles the unit on the fly:
    // metric → imperial → nautical. The chosen unit persists per browser.
    const scaleUnits = ['metric', 'imperial', 'nautical'];
    const storedUnit = localStorage.getItem('fttak.map.scaleUnit');
    const scaleCtrl = new maplibregl.ScaleControl({
      maxWidth: 120,
      unit: scaleUnits.includes(storedUnit) ? storedUnit : 'metric',
    });
    map.addControl(scaleCtrl, 'bottom-left');
    const scaleEl = scaleCtrl._container;
    if (scaleEl) {
      scaleEl.style.cursor = 'pointer';
      scaleEl.title = 'Click to switch units (metric / imperial / nautical)';
      scaleEl.addEventListener('click', () => {
        const next =
          scaleUnits[(scaleUnits.indexOf(scaleCtrl.options.unit) + 1) % scaleUnits.length];
        scaleCtrl.setUnit(next);
        localStorage.setItem('fttak.map.scaleUnit', next);
      });
    }

    // Right-click: suppress the browser menu and open ours. Pins handle their
    // own contextmenu (and stop propagation), so this path only has to
    // distinguish shape geometry (hit-test the GL layers) from empty map.
    map.on('contextmenu', (e) => {
      e.originalEvent?.preventDefault();
      const layers = ['tak-shapes-fill', 'tak-shapes-line'].filter((l) => map.getLayer(l));
      const hits = layers.length ? map.queryRenderedFeatures(e.point, { layers }) : [];
      const shape = hits.find((h) => h.properties?.uid); // topmost hit wins
      // Geofences render in MapDrawTools under their own source; a shape hit
      // wins (it draws above), otherwise offer the fence menu.
      const fenceLayers = ['fttak-geofences-fill', 'fttak-geofences-line'].filter((l) => map.getLayer(l));
      const fenceHits = !shape && fenceLayers.length
        ? map.queryRenderedFeatures(e.point, { layers: fenceLayers })
        : [];
      const fence = fenceHits.find((h) => h.properties?.id != null);
      // Modeled 3D objects and GPU track dots have no DOM pin to intercept the
      // right-click — hit-test the dot layer (modeled frames keep an invisible
      // but pickable circle there) and resolve the uid to the live frame or
      // member so the full pin menu opens instead of the empty-map one.
      let dotObject = null;
      if (!shape && !fence && map.getLayer('tak-tracks-dot')) {
        let dot = null;
        try {
          dot = map
            .queryRenderedFeatures(e.point, { layers: ['tak-tracks-dot'] })
            .find((h) => h.properties?.uid) ?? null;
        } catch { /* layer mid-style-swap — empty-map menu this once */ }
        if (dot) {
          const uid = dot.properties.uid;
          const member = (membersPropRef.current ?? []).find((m) => m.uid === uid);
          const frame = member ? null : (markersPropRef.current ?? []).find((f) => f.uid === uid);
          // Same EUD guard as the pin menu: never offer edit/delete on live
          // member self-positions.
          const isEud = !!member || String(frame?.type ?? '').startsWith('a-f-G-U');
          const lat = Number(member ? member.lastPoint?.lat : frame?.lat);
          const lon = Number(member ? member.lastPoint?.lon : frame?.lon);
          dotObject = {
            kind: 'pin',
            uid,
            label: member?.callsign || frame?.callsign || dot.properties.label || uid,
            type: member?.type ?? frame?.type ?? null,
            lat: Number.isFinite(lat) ? lat : e.lngLat.lat,
            lon: Number.isFinite(lon) ? lon : e.lngLat.lng,
            deletable: !isEud,
          };
        }
      }
      openMenuRef.current?.({
        x: e.point.x,
        y: e.point.y,
        lat: e.lngLat.lat,
        lon: e.lngLat.lng,
        object: shape
          ? { kind: 'shape', uid: shape.properties.uid, label: shape.properties.label }
          : fence
            ? {
                kind: 'fence',
                id: fence.properties.id,
                label: fence.properties.name,
                active: fence.properties.active === true || fence.properties.active === 'true',
              }
            : dotObject,
      });
    });

    // Detail popup for dot-layer objects: modeled 3D tracks/members/markers and
    // plain GPU dots have no DOM pin, so a plain click hit-tests the layer
    // (modeled frames keep an invisible, pickable circle) and opens the same
    // popup content their 2D pin would. One at a time; closes on the next map
    // click like any maplibre popup.
    let dotPopup = null;
    const openDotPopup = (e) => {
      dotPopup?.remove();
      dotPopup = null;
      if (!map.getLayer('tak-tracks-dot')) return;
      let hit = null;
      try {
        hit = map
          .queryRenderedFeatures(e.point, { layers: ['tak-tracks-dot'] })
          .find((h) => h.properties?.uid) ?? null;
      } catch { /* layer mid-style-swap */ }
      if (!hit) return;
      const uid = hit.properties.uid;
      const member = (membersPropRef.current ?? []).find((m) => m.uid === uid);
      const frame = member ? null : (markersPropRef.current ?? []).find((f) => f.uid === uid);
      const detail = member ? memberDetail(member) : frame ? frameDetail(frame) : null;
      if (!detail) return;
      dotPopup = new maplibregl.Popup({
        offset: 12,
        closeButton: false,
        className: 'tak-popup',
      })
        .setLngLat(hit.geometry.coordinates)
        .setHTML(popupHtml(detail))
        .addTo(map);
    };

    map.on('click', (e) => {
      // Gateway placement wins: one click drops the gateway at the clicked point.
      if (placeGatewayRef.current) {
        const pg = placeGatewayRef.current;
        setPlaceGateway(null);
        window.dispatchEvent(new CustomEvent('fttak:gateway-place-at',
          { detail: { id: pg.id, lat: e.lngLat.lat, lon: e.lngLat.lng } }));
        return;
      }
      // Relocate mode wins over placement: one click moves the marker.
      if (moveForRef.current) {
        const mv = moveForRef.current;
        setMoveFor(null);
        updateMarker(mv.uid, { lat: e.lngLat.lat, lon: e.lngLat.lng });
        return;
      }

      if (!addModeRef.current) {
        openDotPopup(e); // no-op without a dot/model hit
        return;
      }
      // Keep the placement form on-screen: clamp the anchor so the panel
      // (≈240×250) never slides off the right/bottom edge of the map.
      const box = map.getContainer();
      const x = Math.min(Math.max(e.point.x, 12), Math.max(12, box.clientWidth - 252));
      const y = Math.min(Math.max(e.point.y, 12), Math.max(12, box.clientHeight - 262));
      setDraft({ id: Date.now(), lat: e.lngLat.lat, lon: e.lngLat.lng, x, y });
    });

    // Persist the camera on moveend (debounced — fitBounds/flyTo and drag
    // gestures can fire several times in quick succession).
    let viewTimer = null;
    // Shrink DOM pins as the camera zooms out (full size at z≥13, down to 50%
    // by z≤10) via a CSS var — MapLibre owns each marker root's transform, so
    // the children scale instead (see .tak-marker > * in theme.css).
    const applyMarkerScale = () => {
      const z = map.getZoom();
      const el = containerRef.current;
      if (!el) return;
      // Full size at z≥13, shrinking to a 35% floor by regional zoom.
      el.style.setProperty('--marker-scale', (zoomMarkerScale(z) * markerSizeFactor()).toFixed(3));
      // Label text scales independently via its own pure factor (no zoom
      // coupling) — theme.css multiplies .tak-marker__label font-size by it.
      el.style.setProperty('--label-scale', labelSizeFactor().toFixed(3));
      // Wide zooms: hundreds of callsign labels (e.g. an AIS feed) bury the
      // map — auto-hide them below the "Track labels from zoom" setting
      // (default z9, UI floor z3); hovering a pin still reveals its name.
      // Was hardcoded to z11 regardless of the setting, so dragging the
      // slider below 11 visibly did nothing for DOM-rendered glyph pins
      // (only the separate GPU dot-label layer actually followed it).
      el.classList.toggle('operator__map--far', z < (Number(getSettings().trackLabelZoom) || 9));
    };
    map.on('zoom', applyMarkerScale);
    applyMarkerScale();

    // Altitude stem: lift each air track's icon off the ground by the true
    // screen projection of its altitude at the current tilt — hae metres ÷
    // metres-per-pixel × sin(pitch). Collapses to 0 in 2D (sin 0), grows as you
    // tilt into 3D. Clamped so a high-altitude track zoomed in stays on-screen.
    const applyAltitude = () => {
      const pitch = map.getPitch();
      const zoom = map.getZoom();
      const sinP = Math.sin((pitch * Math.PI) / 180);
      for (const entry of markerMapRef.current.values()) {
        const pin = entry.pin;
        const elm = entry.marker.getElement();
        if (!pin?.air || !elm) continue;
        const lat = pin.lat ?? map.getCenter().lat;
        const mpp = (156543.03392 * Math.cos((lat * Math.PI) / 180)) / 2 ** zoom;
        const liftPx = Math.max(0, Math.min(600, ((pin.hae || 0) / mpp) * sinP));
        elm.style.setProperty('--lift', `${liftPx.toFixed(1)}px`);
        // Keep the altitude readout live without rebuilding the icon. Only write
        // when the text actually changes — assigning textContent replaces the
        // text node even if the string is identical, which flickered the label
        // on every reconcile/move (the reported ~5s flash, ADS-B update rate).
        const lbl = elm.querySelector('.tak-marker__label');
        const next = pin.hae ? `${pin.label}  ${altitudeFt(pin.hae).toLocaleString()}ft` : pin.label;
        if (lbl && lbl.textContent !== next) {
          lbl.textContent = next;
        }
      }
    };
    applyAltitudeRef.current = applyAltitude;
    map.on('zoom', applyAltitude);
    map.on('pitch', applyAltitude);
    map.on('move', applyAltitude);
    applyAltitude();

    map.on('moveend', () => {
      clearTimeout(viewTimer);
      viewTimer = setTimeout(() => {
        try {
          const c = map.getCenter();
          localStorage.setItem(
            VIEW_KEY,
            JSON.stringify({
              lng: c.lng,
              lat: c.lat,
              zoom: map.getZoom(),
              bearing: map.getBearing(),
              pitch: map.getPitch(),
              terrain: !!map.getTerrain(),
              mode: viewModeRef.current,
            })
          );
        } catch {
          /* map gone or storage unavailable */
        }
      }, 300);
    });

    map.on('load', () => {
      loadedRef.current = true;
      setStyleLoaded(true); // safe now to hand the map to the child tools
      ensureShapeLayers(map);
      if (shapeDataRef.current) {
        map.getSource(SHAPE_SOURCE).setData(shapeDataRef.current);
      }
      ensureTrackLayers(map);
      if (trackDataRef.current) {
        map.getSource(TRACK_SOURCE).setData(trackDataRef.current);
      }
      // Restore the view mode the operator left the map in (the pitch itself is
      // already restored from the saved camera). A fresh browser may start in
      // the defaultMapMode setting — no saved pitch then, so tilt into it.
      if (viewModeRef.current !== '2d') {
        applyTerrain(map, true);
        if (!view) map.easeTo({ pitch: 60, duration: 500 });
      }
      map.resize();
      if (onReady) onReady(map);

      // Server-defined ATAK map sources become selectable base layers in the
      // switcher. Built-ins (OSM/Esri) are skipped — Street/Dark/Satellite
      // already cover them — so only user-added sources appear.
      // Server-defined ATAK map sources become toggleable raster OVERLAYS with
      // per-source opacity (the Layers panel's checkbox+slider rows), rendered
      // above the base map but under every marker/shape layer.
      getMapSources().then((sources) => {
        const m = mapRef.current;
        if (!Array.isArray(sources) || !m) return;
        const custom = sources.filter((s) => !s.builtIn && s.webUrl);
        const prefs = loadOverlayPrefs();
        const firstNonBase = m.getStyle()?.layers?.find((l) => !l.id.startsWith('base-'))?.id;
        const state = {};
        for (const s of custom) {
          const st = { on: prefs[s.id]?.on ?? false, opacity: prefs[s.id]?.opacity ?? 100 };
          // Plain XYZ sources route through the server's tile cache; anything
          // the proxy can't template (WMS-style URLs) stays direct.
          const isXyz = ['{z}', '{x}', '{y}'].every((p) => s.webUrl.includes(p));
          try {
            if (!m.getSource(`src-${s.id}`)) {
              m.addSource(`src-${s.id}`, {
                type: 'raster',
                tiles: [isXyz ? tileProxyUrl(s.id) : s.webUrl],
                tileSize: 256,
                maxzoom: s.maxZoom ?? 19,
              });
            }
            if (!m.getLayer(`ovl-${s.id}`)) {
              m.addLayer({
                id: `ovl-${s.id}`,
                type: 'raster',
                source: `src-${s.id}`,
                layout: { visibility: st.on ? 'visible' : 'none' },
                paint: { 'raster-opacity': st.opacity / 100 },
              }, firstNonBase);
            }
          } catch {
            continue; // malformed url — skip this source, keep the rest
          }
          state[s.id] = st;
        }
        setMapSources(custom.map((s) => ({ id: s.id, name: s.name, type: sourceKind(s.webUrl) })));
        setOverlays((prev) => ({ ...prev, ...state }));
      });

      // Map Studio's generated vector packages (building footprints, Planetiler).
      // AUTO mode is driven by the effect near the top (it fires once these land
      // via the studioPackages dep). For a restored MANUAL session, re-apply the
      // saved package subset (dropping any since deleted).
      getMapPackages().then((pkgs) => {
        if (!Array.isArray(pkgs)) return;
        setStudioPackages(pkgs);
        if (!buildingsAuto && buildingsOn) {
          const names = buildingsPkgs.filter((n) => pkgs.some((p) => p.name === n));
          appliedBuildingsRef.current = names;
          setBuildingsPkgs(names);
          setBuildingsOn(names.length > 0);
          applyBuildings(mapRef.current, names);
        }
      });

      // Offline maps stored on the server become toggleable layers too, served
      // straight from their MBTiles — they keep working with no internet.
      getOfflineMapLayers().then((layers) => {
        const m = mapRef.current;
        if (!Array.isArray(layers) || !m) return;
        // Elevation (DEM) downloads prime the 3D-terrain tile cache; they are
        // not viewable imagery, so they never become raster overlay layers.
        const viewable = layers.filter((l) => !l.dem);
        const prefs = loadOverlayPrefs();
        const firstNonBase = m.getStyle()?.layers?.find((l) => !l.id.startsWith('base-'))?.id;
        const state = {};
        for (const l of viewable) {
          const key = `off-${l.id}`;
          const st = { on: prefs[key]?.on ?? false, opacity: prefs[key]?.opacity ?? 100 };
          try {
            if (!m.getSource(`src-${key}`)) {
              m.addSource(`src-${key}`, {
                type: 'raster',
                tiles: [`${window.location.origin}/api/offlinemaps/${l.id}/tiles/{z}/{x}/{y}`],
                tileSize: 256,
                // maxzoom lets MapLibre overzoom the deepest stored level, so
                // the layer stays readable past what was downloaded.
                maxzoom: l.maxZoom ?? 19,
                bounds: Array.isArray(l.bounds) && l.bounds.length === 4 ? l.bounds : undefined,
              });
            }
            if (!m.getLayer(`ovl-${key}`)) {
              m.addLayer({
                id: `ovl-${key}`,
                type: 'raster',
                source: `src-${key}`,
                layout: { visibility: st.on ? 'visible' : 'none' },
                paint: { 'raster-opacity': st.opacity / 100 },
              }, firstNonBase);
            }
          } catch {
            continue;
          }
          state[key] = st;
        }
        setOfflineLayers(viewable);
        setOverlays((prev) => ({ ...prev, ...state }));
      });

      // Imported KMZ GroundOverlays: georeferenced images draped on their
      // LatLonBox (KML rotation honored, CCW about the centre). Enabled state
      // and opacity are SERVER-side (shared by every operator), unlike the
      // per-browser raster-overlay prefs above.
      getImageOverlays().then((list) => {
        const m = mapRef.current;
        if (!Array.isArray(list) || !m) return;
        const firstNonBase = m.getStyle()?.layers?.find((l) => !l.id.startsWith('base-'))?.id;
        const state = {};
        for (const o of list) {
          const key = `img-${o.id}`;
          const cLat = (o.north + o.south) / 2;
          const cLon = (o.east + o.west) / 2;
          const mLat = 111320;
          const mLon = 111320 * Math.max(0.2, Math.cos((cLat * Math.PI) / 180));
          const hw = ((o.east - o.west) / 2) * mLon;
          const hh = ((o.north - o.south) / 2) * mLat;
          const rot = ((o.rotationDeg || 0) * Math.PI) / 180;
          // Image corner order: TL, TR, BR, BL. A gx:LatLonQuad overlay (ATAK
          // GRG exports) carries its exact corners; otherwise derive them from
          // the LatLonBox + rotation.
          const corners = Array.isArray(o.quad) && o.quad.length === 4
            ? o.quad.map(([lat, lon]) => [lon, lat])
            : [[-hw, hh], [hw, hh], [hw, -hh], [-hw, -hh]].map(([x, y]) => [
                cLon + (x * Math.cos(rot) - y * Math.sin(rot)) / mLon,
                cLat + (x * Math.sin(rot) + y * Math.cos(rot)) / mLat,
              ]);
          // Axis-aligned extent of the (possibly rotated/quad) overlay — the
          // server warps the image into these XYZ tiles, which MapLibre drapes
          // on the DEM (an `image` source stays a flat sea-level plane → floats
          // in 3D). Tiles outside the overlay shape come back empty (transparent).
          const bounds = [
            Math.min(...corners.map((c) => c[0])), Math.min(...corners.map((c) => c[1])),
            Math.max(...corners.map((c) => c[0])), Math.max(...corners.map((c) => c[1])),
          ];
          try {
            if (!m.getSource(`src-${key}`)) {
              m.addSource(`src-${key}`, {
                type: 'raster', tiles: [imageOverlayTilesUrl(o.id)], tileSize: 256, bounds, minzoom: 0, maxzoom: 24,
              });
            }
            if (!m.getLayer(`ovl-${key}`)) {
              m.addLayer({
                id: `ovl-${key}`,
                type: 'raster',
                source: `src-${key}`,
                layout: { visibility: o.enabled ? 'visible' : 'none' },
                paint: { 'raster-opacity': (o.opacityPct ?? 70) / 100, 'raster-fade-duration': 0 },
              }, firstNonBase);
            }
          } catch {
            continue;
          }
          state[key] = { on: !!o.enabled, opacity: o.opacityPct ?? 70 };
        }
        setImageOverlays(list);
        setOverlays((prev) => ({ ...prev, ...state }));
      });

      // The download-area tool is admin-only (it queues server-side downloads).
      getMe().then((who) => setIsAdminUser(who?.role === 'administrator'));
    });
    mapRef.current = map;
    setMapReady(true);
    map.on('moveend', () => setViewEpoch((v) => v + 1)); // re-cull DOM pins to the new view

    // MapLibre sizes its canvas from the container at construction time, which
    // can be before flex layout settles (→ a short map). Keep the canvas matched
    // to the container with a ResizeObserver (also handles the roster collapse).
    const observer = new ResizeObserver(() => {
      try {
        map.resize();
      } catch {
        /* map gone */
      }
    });
    if (containerRef.current) {
      observer.observe(containerRef.current);
    }

    return () => {
      observer.disconnect();
      clearTimeout(viewTimer);
      try {
        map.remove();
      } catch {
        /* already gone */
      }
      mapRef.current = null;
      setMapReady(false);
      setStyleLoaded(false); // the next map must re-earn the style-loaded gate
      baseCtrlRef.current = null;
      markerMapRef.current.clear();
      loadedRef.current = false;
      fittedRef.current = false;
      shapeDataRef.current = null;
      shapeJsonRef.current = '';
      trackDataRef.current = null;
      trackJsonRef.current = '';
      modelLayerRef.current = null; // died with the map's GL context
      modelJsonRef.current = '';
      setModelsReady(false);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Crosshair cursor while placing or relocating; Esc cancels a pending move.
  useEffect(() => {
    const map = mapRef.current;
    if (!map) return;
    map.getCanvas().style.cursor = addMode || moveFor || placeGateway ? 'crosshair' : '';
  }, [addMode, moveFor, placeGateway]);

  useEffect(() => {
    if (!moveFor && !placeGateway) return undefined;
    const onKey = (e) => {
      if (e.key === 'Escape') { setMoveFor(null); setPlaceGateway(null); }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [moveFor, placeGateway]);

  // Arm gateway click-to-place from the roster's 📍 button.
  useEffect(() => {
    const onArm = (e) => { if (e.detail?.id) setPlaceGateway({ id: e.detail.id, name: e.detail.name || 'gateway' }); };
    window.addEventListener('fttak:place-gateway', onArm);
    return () => window.removeEventListener('fttak:place-gateway', onArm);
  }, []);

  // ---- multi-select (box / lasso) ----
  // While a mode is armed the map pan is suspended so the drag draws the
  // selection region instead of moving the camera; Esc cancels.
  useEffect(() => {
    const map = mapRef.current;
    if (!map) return;
    selectModeRef.current = selectMode;
    if (selectMode) {
      map.dragPan.disable();
      map.getCanvas().style.cursor = 'crosshair';
    } else {
      map.dragPan.enable();
      map.getCanvas().style.cursor = addMode ? 'crosshair' : '';
    }
  }, [selectMode, addMode]);

  useEffect(() => {
    const el = containerRef.current;
    if (!el) return undefined;

    let overlay = null; // the drawn rect (div) or lasso (svg path)
    let pts = []; // px points of the drag
    let dragging = false;

    const relative = (ev) => {
      const r = el.getBoundingClientRect();
      return { x: ev.clientX - r.left, y: ev.clientY - r.top };
    };

    const clearOverlay = () => {
      overlay?.remove();
      overlay = null;
    };

    const insideRect = (p, a, b) =>
      p.x >= Math.min(a.x, b.x) && p.x <= Math.max(a.x, b.x) &&
      p.y >= Math.min(a.y, b.y) && p.y <= Math.max(a.y, b.y);

    // Standard ray-cast point-in-polygon on the px ring.
    const insidePoly = (p, ring) => {
      let inside = false;
      for (let i = 0, j = ring.length - 1; i < ring.length; j = i, i += 1) {
        const a = ring[i];
        const b = ring[j];
        if ((a.y > p.y) !== (b.y > p.y) &&
            p.x < ((b.x - a.x) * (p.y - a.y)) / (b.y - a.y) + a.x) {
          inside = !inside;
        }
      }
      return inside;
    };

    const finish = () => {
      const map = mapRef.current;
      const mode = selectModeRef.current;
      if (!map || !mode || pts.length < 2) {
        clearOverlay();
        dragging = false;
        return;
      }

      // The download-area tool reuses the box drag, but the result is a bbox
      // for the offline-map dialog rather than a selection.
      if (mode === 'area') {
        const a = map.unproject([pts[0].x, pts[0].y]);
        const b = map.unproject([pts[pts.length - 1].x, pts[pts.length - 1].y]);
        setAreaDraft({
          minLat: Math.min(a.lat, b.lat),
          maxLat: Math.max(a.lat, b.lat),
          minLon: Math.min(a.lng, b.lng),
          maxLon: Math.max(a.lng, b.lng),
        });
        setSelectMode(null);
        clearOverlay();
        dragging = false;
        return;
      }

      const hit = new Set();
      for (const entry of markerMapRef.current.values()) {
        const pin = entry.pin;
        if (!pin?.uid) continue;
        const px = map.project(entry.marker.getLngLat());
        const isIn = mode === 'box'
          ? insideRect(px, pts[0], pts[pts.length - 1])
          : insidePoly(px, pts);
        if (isIn) hit.add(pin.uid);
      }

      // GPU track dots (AIS/ADS-B on the 'tak-tracks-dot' circle layer — most
      // vessels under LOD/overflow) have no DOM marker, so the loop above
      // never sees them: query the rendered features over the drag's pixel
      // bounds too. The bbox over-selects for a lasso, so each dot's projected
      // point is re-tested against the drawn ring with the same ray-cast used
      // for pins. Only *rendered* dots are returned (layer filter and zoom
      // respected — selection matches what's on screen), and the Set dedupes
      // tile-boundary duplicates by uid.
      if (map.getLayer('tak-tracks-dot')) {
        let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
        for (const q of pts) {
          if (q.x < minX) minX = q.x;
          if (q.x > maxX) maxX = q.x;
          if (q.y < minY) minY = q.y;
          if (q.y > maxY) maxY = q.y;
        }
        let dots = [];
        try {
          dots = map.queryRenderedFeatures(
            [[minX, minY], [maxX, maxY]], { layers: ['tak-tracks-dot'] });
        } catch { /* layer mid-style-swap — pins-only selection this once */ }
        for (const f of dots) {
          const uid = f?.properties?.uid;
          if (!uid) continue;
          if (mode === 'lasso'
              && !insidePoly(map.project(f.geometry.coordinates), pts)) continue;
          hit.add(uid);
        }
      }

      // Cap the merged set (see MAX_SELECTION). Set iteration is insertion
      // order, so the few interactive DOM pins win over excess feed dots.
      if (hit.size > MAX_SELECTION) {
        const keep = new Set();
        for (const uid of hit) {
          keep.add(uid);
          if (keep.size === MAX_SELECTION) break;
        }
        setSelected(keep);
        setBulkState({ ok: false, label: `Selection capped at ${MAX_SELECTION}` });
      } else {
        setSelected(hit);
      }
      setSelectMode(null); // one-shot: release returns the map to normal
      clearOverlay();
      dragging = false;
    };

    const onDown = (ev) => {
      if (!selectModeRef.current || ev.button !== 0) return;
      ev.preventDefault();
      dragging = true;
      pts = [relative(ev)];
      if (selectModeRef.current !== 'lasso') {
        overlay = document.createElement('div');
        overlay.className = 'select-rect';
        el.appendChild(overlay);
      } else {
        overlay = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        overlay.setAttribute('class', 'select-lasso');
        overlay.innerHTML = '<path d="" />';
        el.appendChild(overlay);
      }
    };

    const onMove = (ev) => {
      if (!dragging || !overlay) return;
      const p = relative(ev);
      if (selectModeRef.current !== 'lasso') {
        pts = [pts[0], p];
        const [a, b] = pts;
        Object.assign(overlay.style, {
          left: `${Math.min(a.x, b.x)}px`,
          top: `${Math.min(a.y, b.y)}px`,
          width: `${Math.abs(b.x - a.x)}px`,
          height: `${Math.abs(b.y - a.y)}px`,
        });
      } else {
        pts.push(p);
        overlay.querySelector('path')?.setAttribute(
          'd', `M${pts.map((q) => `${q.x} ${q.y}`).join('L')}`);
      }
    };

    const onUp = () => {
      if (dragging) finish();
    };

    const onKey = (ev) => {
      if (ev.key !== 'Escape') return;
      if (selectModeRef.current) {
        setSelectMode(null);
        clearOverlay();
        dragging = false;
      } else {
        setSelected((prev) => (prev.size ? new Set() : prev));
      }
    };

    el.addEventListener('pointerdown', onDown, true);
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
    window.addEventListener('keydown', onKey);
    return () => {
      el.removeEventListener('pointerdown', onDown, true);
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
      window.removeEventListener('keydown', onKey);
      clearOverlay();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Paint selection state onto the live marker elements (reapplied after
  // reconciles, which rewrite className).
  useEffect(() => {
    for (const entry of markerMapRef.current.values()) {
      entry.marker.getElement()?.classList.toggle(
        'tak-marker--selected', selected.has(entry.pin?.uid));
    }
  }, [selected, members, markers]);

  // Callsign labels toggle — applied via a class on the map container (which
  // hosts the marker DOM) so it never touches React's className on the div
  // (MapLibre adds its own classes to the same element).
  useEffect(() => {
    containerRef.current?.classList.toggle('operator__map--no-labels', !settings.showLabels);
  }, [settings.showLabels]);

  // Track-label zoom threshold (Map settings) — applied live to the GL layer.
  useEffect(() => {
    const map = mapRef.current;
    if (!map || !map.getLayer('tak-tracks-label')) return;
    const z = Math.min(16, Math.max(3, Number(settings.trackLabelZoom) || 9));
    map.setLayerZoomRange('tak-tracks-label', z, 24);
  }, [settings.trackLabelZoom, mapReady]);

  // Object size (Map settings) — multiplies the zoom-based --marker-scale so
  // every DOM pin glyph (2525 symbols, feed glyphs, dots, emergency glyphs)
  // rescales live, and rebuilds the GPU dot sizing to match. 100% is a no-op:
  // the factor is 1 and everything reverts to the stock expressions.
  useEffect(() => {
    const map = mapRef.current;
    const factor = markerSizeFactor();
    const el = containerRef.current;
    if (el && map) {
      el.style.setProperty(
        '--marker-scale',
        (zoomMarkerScale(map.getZoom()) * factor).toFixed(3)
      );
    }
    if (map?.getLayer('tak-tracks-dot')) {
      map.setPaintProperty('tak-tracks-dot', 'circle-radius', trackDotRadius(factor));
    }
  }, [settings.markerSize, mapReady]);

  // Label size (Map settings) — a pure multiplier, deliberately not coupled to
  // zoom (labels keep their own visibility logic): DOM callsign/shape labels
  // scale via the --label-scale var in theme.css, GL track labels via
  // text-size. 100% reproduces the stock 10px sizing exactly.
  useEffect(() => {
    const factor = labelSizeFactor();
    containerRef.current?.style.setProperty('--label-scale', factor.toFixed(3));
    const map = mapRef.current;
    if (map?.getLayer('tak-tracks-label')) {
      map.setLayoutProperty('tak-tracks-label', 'text-size', 10 * factor);
    }
  }, [settings.labelSize, mapReady]);

  // Default-basemap setting applies live, but only while the user hasn't made
  // an explicit in-map choice (which persists under BASE_KEY and wins).
  useEffect(() => {
    if (!localStorage.getItem(BASE_KEY)) baseCtrlRef.current?.activate(settings.basemap);
  }, [settings.basemap]);

  // Context menu dismissal: click-away, Escape, or any map movement (the menu
  // is screen-anchored and would drift off its target).
  useEffect(() => {
    if (!menu) return undefined;
    const onDown = (ev) => {
      if (!menuElRef.current?.contains(ev.target)) setMenu(null);
    };
    const onKey = (ev) => {
      if (ev.key === 'Escape') setMenu(null);
    };
    const onMove = () => setMenu(null);
    window.addEventListener('mousedown', onDown);
    window.addEventListener('keydown', onKey);
    const map = mapRef.current;
    map?.on('movestart', onMove);
    return () => {
      window.removeEventListener('mousedown', onDown);
      window.removeEventListener('keydown', onKey);
      map?.off('movestart', onMove);
    };
  }, [menu]);

  // Track the render-distance window: viewport + margin, refreshed when the
  // camera settles (moveend fires once per gesture, so this stays cheap) and
  // when the operator moves the Render distance slider.
  useEffect(() => {
    const map = mapRef.current;
    if (!mapReady || !map) return undefined;
    const km = renderMarginKm(settings.renderDistanceKm);
    const update = () => setViewBounds(expandedBounds(map, km));
    update();
    map.on('moveend', update);
    return () => {
      map.off('moveend', update);
    };
  }, [mapReady, settings.renderDistanceKm]);

  // Lazy 3D-model layer: three.js only downloads when a 3D mode first
  // activates, so 2D-only operators never fetch the chunk. The custom layer
  // inserts beneath the track labels (callsigns draw above models) and stays
  // for the map's life — leaving 3D just renders zero instances. There are no
  // basemap setStyle swaps in this map (base layers toggle via visibility), so
  // the layer never needs re-adding.
  useEffect(() => {
    if (viewMode === '2d' || modelLayerRef.current || !mapReady) return undefined;
    let gone = false;
    import('../models3d.js')
      .then((mod) => {
        if (gone) return;
        const map = mapRef.current;
        if (!map) return;
        const attach = () => {
          if (gone || !mapRef.current || modelLayerRef.current) return;
          try {
            ensureTrackLayers(map); // the label layer is the insertion anchor
            const handle = mod.createModelLayer(map);
            map.addLayer(handle.layer, 'tak-tracks-label');
            // TERRAIN ORDERING INVARIANT: with terrain on, maplibre batches
            // draped layers (fill/line/raster/background/hillshade) into
            // render-to-texture stacks and flushes each stack by drawing the
            // whole terrain mesh to the canvas. Any draped layer ABOVE this
            // custom layer therefore repaints terrain OVER the just-drawn
            // models every frame — models render (verified at the GL level)
            // and are then buried. Keep the model layer above every draped
            // layer; symbols/circles are not draped, so labels stay on top
            // whenever the style order allows it. moveLayer fires styledata,
            // so the handler must be (and is) a no-op once order is correct.
            const DRAPED = new Set(['fill', 'line', 'raster', 'background', 'hillshade']);
            const healOrder = () => {
              const m = mapRef.current;
              if (!m || modelLayerRef.current !== handle) return;
              try {
                const layers = m.getStyle()?.layers || [];
                const meIdx = layers.findIndex((l) => l.id === handle.layer.id);
                if (meIdx === -1) return;
                let topDraped = -1;
                for (let i = layers.length - 1; i > meIdx; i -= 1) {
                  if (DRAPED.has(layers[i].type)) { topDraped = i; break; }
                }
                if (topDraped === -1) return; // nothing draped above us — order is fine
                m.moveLayer(handle.layer.id, layers[topDraped + 1]?.id); // undefined → top
              } catch { /* style mid-swap — the next styledata retries */ }
            };
            modelLayerRef.current = handle; // before healOrder — it checks this handle
            healOrder();
            map.on('styledata', healOrder); // dies with the map; the layer lives as long
            setModelsReady(true);
          } catch (err) {
            console.warn('3D model layer failed — tracks stay pins/dots', err);
          }
        };
        if (loadedRef.current) attach();
        else map.once('load', attach);
      })
      .catch((err) => console.warn('3D models module failed to load', err));
    return () => { gone = true; };
  }, [viewMode, mapReady]);

  // Ground-elevation staleness: models placed before their DEM tile loaded sit
  // at 0 m (sea level inside the terrain) and the modelJson diff-guard means
  // nothing corrects them on a quiet/static scene. When DEM tiles finish
  // loading while a 3D mode is active, drop the elevation memo and bump the
  // reconcile (debounced — tile batches fire sourcedata repeatedly).
  useEffect(() => {
    const map = mapRef.current;
    if (!mapReady || !map || viewMode === '2d') return undefined;
    let timer = null;
    const onData = (e) => {
      if (e.sourceId !== TERRAIN_SOURCE || !e.isSourceLoaded) return;
      if (timer) clearTimeout(timer);
      timer = setTimeout(() => {
        timer = null;
        elevCacheRef.current.clear(); // re-sample against the fresh DEM
        setViewEpoch((v) => v + 1);
      }, 250);
    };
    map.on('sourcedata', onData);
    return () => {
      if (timer) clearTimeout(timer);
      map.off('sourcedata', onData);
    };
  }, [mapReady, viewMode]);

  // Keep the Layers panel's 3D-terrain checkbox in sync with the map's mode
  // button (both drive the same map.setTerrain), via the 'terrain' event it
  // also uses. If any path drops terrain while a 3D mode is active, the mode
  // follows it back to 2D (the setter is idempotent, so no loop). Lives up
  // here because every hook must sit ABOVE the failed early-return below —
  // after a WebGL init failure React would otherwise see fewer hooks and
  // crash the whole component instead of rendering the MAP UNAVAILABLE notice.
  useEffect(() => {
    const m = mapRef.current;
    if (!mapReady || !m) return undefined;
    const sync = () => {
      const on = !!m.getTerrain();
      setTerrainOn(on);
      // Only after load: before it, a restored 3D mode simply hasn't had
      // applyTerrain run yet — forcing 2D here would cancel the restore.
      if (!on && loadedRef.current && viewModeRef.current !== '2d') setMapModeRef.current?.('2d');
    };
    m.on('terrain', sync);
    sync();
    return () => m.off('terrain', sync);
  }, [mapReady]);

  // Reconcile shapes + pins on every data change. Updates are diffed against
  // what is already on the map: the GeoJSON source only gets setData() when
  // the shape data really changed, and a marker's DOM/popup is only rebuilt
  // when its rendered signature changed (both were full rebuilds every 5s
  // poll tick before — the cause of the reported screen flicker).
  useEffect(() => {
    const map = mapRef.current;
    if (!map) return;

    // Hidden-mission filtering first: objects whose uid belongs to a hidden
    // mission (and no visible one) don't render at all — pins and shapes.
    const frames =
      hiddenUids && hiddenUids.size > 0
        ? (markers ?? []).filter((f) => !hiddenUids.has(f.uid))
        : markers ?? [];
    // Split CoT frames three ways: vertex-ring / circle frames become GL
    // geometry; dense air/sea feed tracks (ADS-B/AIS) render on the GPU track
    // layer; the rest stay DOM point pins (EUDs, operator markers — few and
    // interactive). Routing the high-cardinality feeds off the DOM is what lets
    // the map stay smooth under a thousand-track load.
    // Server-published geofence CoT shapes (uid "geofence-*", broadcast so ATAK
    // draws the rings) are skipped here — MapDrawTools already renders fences
    // from /api/geofences, and drawing both would double-render every fence.
    const shapeFrames = frames.filter((f) => isShapeFrame(f) && !String(f.uid || '').startsWith('geofence-'));
    // Sea tracks ride the GPU track layer (AIS is high-cardinality). AIR tracks,
    // and any track the feed tagged with a glyph icon (vessel/aircraft), stay
    // DOM pins so they can carry the altitude stem / glyph — the default 'dot'
    // keeps AIS on the fast GPU layer.
    // Any explicit non-dot icon (vessel/aircraft/symbol) rides the DOM layer so
    // it can carry the glyph / 2525 symbol — only the default 'dot' stays on the
    // fast GPU dot layer.
    const glyphIcon = (f) => !!f.icon && f.icon !== 'dot';
    // Level-of-detail: below LOD_ZOOM the glyph/air exceptions are pointless
    // (icons and altitude stems are sub-pixel noise at that scale), so every
    // feed track rides the GPU dot layer and the DOM stays light.
    let zoom = null;
    try { zoom = map.getZoom(); } catch { /* map torn down mid-style-swap */ }
    const lowLod = Number.isFinite(zoom) && zoom < LOD_ZOOM;

    // ---- 3D model lane ----
    // In 3D/3D+ above LOD_ZOOM, air + sea tracks render as instanced GL models
    // (models3d.js) instead of DOM pins. Their frames STAY in TRACK_SOURCE —
    // flagged 'modeled' so the dot goes invisible — which keeps the GL labels
    // and box/lasso picking working unchanged. In 3D+ EUD members and plain
    // operator markers model too; CasEvac/alert/emergency pins always stay DOM.
    // A uid is model+label, or pin, or dot — never two of those.
    // Full 3D models render ONLY in 3D+. Plain 3D is terrain + the normal 2D
    // markers/dots (just tilted) — only aircraft and vessels become meshes, and
    // only when the operator opts into 3D+. Generic markers and members stay
    // flat pins in every mode (3D cones read as clutter, not situational value).
    const use3dPlus = viewMode === '3dplus' && modelsReady && !lowLod;
    const modeledUids = new Set();
    const modelInstances = [];
    if (use3dPlus) {
      // sin(pitch) for the SAME visual-lift cap plain 3D's DOM markers use
      // (applyAltitude's --lift: hae/mpp × sin(pitch), capped at 600px) — see
      // airAlt below.
      const sinPitch = Math.sin((map.getPitch() * Math.PI) / 180);
      // Absolute ground height, metres. getElevationForLngLatZoom already
      // multiplies the DEM by the exaggeration; map.queryTerrainElevation is
      // NOT usable here — in maplibre 4.7.1 it is relative to the camera
      // centre's elevation, so models would bob as the camera pans.
      // Memoized per rounded lat/lon + tileZoom (elevCacheRef — cleared when
      // DEM tiles finish loading): the raw call allocates a tile ID and
      // samples the DEM, and this runs up to MAX_MODELS times per reconcile
      // tick. One LngLat instance is mutated and reused across the loop.
      const elevLL = new maplibregl.LngLat(0, 0);
      const elevCache = elevCacheRef.current;
      const groundAlt = (lat, lon) => {
        try {
          const t = map.terrain;
          if (!t) return 0;
          const tz = map.transform.tileZoom;
          const key = `${lat.toFixed(5)},${lon.toFixed(5)},${tz}`;
          const hit = elevCache.get(key);
          if (hit !== undefined) return hit;
          elevLL.lng = lon;
          elevLL.lat = lat;
          const v = t.getElevationForLngLatZoom(elevLL, tz) || 0;
          if (elevCache.size > 8000) elevCache.clear(); // unbounded feed guard
          elevCache.set(key, v);
          return v;
        } catch { return 0; /* DEM tile not loaded yet — the sourcedata bump re-runs this */ }
      };
      // Air altitude: the model's true mercator Z — but capped to the SAME
      // apparent screen height plain 3D's DOM markers show (hae/mpp ×
      // sin(pitch), capped at 600px — see applyAltitude). Positioning 3D+
      // models at the real, uncapped (and previously exaggeration-scaled)
      // HAE put a 36,000ft airliner at a wildly different apparent height
      // than the exact same aircraft in plain 3D — true perspective and a
      // capped CSS translateY don't naturally agree. 9999999 is the CoT "no
      // value" sentinel and anything past ~30 km is garbage; both terrain-
      // clamp instead of spiking into orbit. Still floored at the (already
      // exaggerated) ground so a low flier never sinks into draped terrain.
      const airAlt = (f, lat, lon) => {
        const hae = Number(f.hae);
        const ground = groundAlt(lat, lon);
        if (!isValidHae(hae)) return ground;
        const mpp = (156543.03392 * Math.cos((lat * Math.PI) / 180)) / 2 ** (zoom ?? 10);
        const capped = sinPitch > 0 ? Math.min(hae, (600 * mpp) / sinPitch) : hae;
        return Math.max(capped, ground);
      };
      const courseOf = (f) => {
        const c = Number(f.course);
        return Number.isFinite(c) ? c : null; // null → no rotation (north)
      };
      // Only aircraft + vessel tracks become 3D models — nearest-first up to the
      // budget; the remainder demotes to GPU dots like the MAX_DOM_PINS overflow.
      // Members and generic markers deliberately stay flat pins (no 3D cones).
      let modelCands = frames.filter(
        (f) => !isShapeFrame(f) && isTrackFrame(f) && validPoint(f.lat, f.lon));
      const room = Math.max(0, MAX_MODELS - modelInstances.length);
      if (modelCands.length > room) {
        let cLat = 0, cLon = 0;
        try {
          const c = map.getCenter();
          cLat = Number(c.lat);
          cLon = Number(c.lng);
        } catch { /* centre unavailable mid-style-swap — rank from 0,0 */ }
        const d2 = (f) => {
          const a = Number(f.lat) - cLat;
          const b = Number(f.lon) - cLon;
          return a * a + b * b;
        };
        modelCands = modelCands.sort((x, y) => d2(x) - d2(y)).slice(0, room);
      }
      for (const f of modelCands) {
        const lat = Number(f.lat);
        const lon = Number(f.lon);
        const air = isAirType(f.type);
        modeledUids.add(f.uid);
        // Stale contacts go standby-grey, matching the DOM pins' stale
        // treatment — a stale ADS-B/AIS contact must not read as live in 3D.
        const stale = isStale(f.time);
        const ground = groundAlt(lat, lon);
        const alt = air ? airAlt(f, lat, lon) : ground;
        modelInstances.push({
          kind: air ? 'aircraft' : 'vessel',
          lat,
          lon,
          alt,
          // Aircraft carry a vertical stem down to the ground so their altitude
          // reads at a glance (ATAK-style); vessels sit on the surface, no stem.
          stemFrom: air && alt > ground + 1 ? ground : null,
          course: courseOf(f),
          color: stale ? STANDBY_COLOR : (f.iconColor || affiliationColor(f.affiliation)),
        });
      }
    }

    // In 3D no track frame is ever a DOM pin — modeled ones are GL models,
    // the overflow stays GPU dots.
    const domTrack = (f) => !lowLod && !use3dPlus && (isAirType(f.type) || glyphIcon(f));
    let trackFrames = frames.filter((f) => !isShapeFrame(f) && isTrackFrame(f) && !domTrack(f));
    let pointFrames = frames.filter(
      (f) => !isShapeFrame(f) && (!isTrackFrame(f) || domTrack(f)) && !modeledUids.has(f.uid));
    // Render-distance cull: DOM pins outside the current view plus the
    // operator's Render distance margin (km beyond each edge, default 20) are
    // not built at all, so pans still reveal neighbours without a pop-in beat.
    // GPU track dots are already cheap; this bounds the expensive DOM count.
    if (loadedRef.current && map && pointFrames.length > 80) {
      try {
        const b = map.getBounds();
        const km = renderMarginKm(settings.renderDistanceKm);
        const midLat = (b.getNorth() + b.getSouth()) / 2;
        const latPad = km / 111;
        const lonPad = km / (111 * Math.max(0.2, Math.cos((midLat * Math.PI) / 180)));
        const s = b.getSouth() - latPad, n = b.getNorth() + latPad;
        const w = b.getWest() - lonPad, e = b.getEast() + lonPad;
        pointFrames = pointFrames.filter((f) => {
          const lat = Number(f.lat), lon = Number(f.lon);
          if (!Number.isFinite(lat) || !Number.isFinite(lon)) return true;
          return lat >= s && lat <= n && lon >= w && lon <= e;
        });
      } catch { /* bounds unavailable mid-style-swap — render all */ }
    }
    // LOD pin budget: zoomed out past LOD_ZOOM the km-based cull can cover the
    // whole world, so cap DOM pins — keep only critical ones (CasEvac, alerts;
    // members arrive via toPins' separate arg and are never dropped) and count
    // the rest for the "Zoom in to load N more markers" chip.
    let suppressed = 0;
    if (lowLod && pointFrames.length > 150) {
      const critical = pointFrames.filter(
        (f) => isCasevacType(f.type) || isAlertType(f.type) || (alertUids && alertUids.has(f.uid))
      );
      suppressed = pointFrames.length - critical.length;
      pointFrames = critical;
    }
    setLodSuppressed(suppressed);
    // GLOBAL DOM budget (overflow mode): neither the zoom LOD nor the km cull
    // caps totals at mid zoom — and in a PITCHED view getBounds() stretches to
    // the horizon, so the km cull removes almost nothing and the raw count can
    // sit over budget even when the local view is sparse. The budget is spent
    // by nearness to the viewport centre (robust under pitch, unlike bounds):
    //   1. critical pins (CasEvac/alert) always keep their DOM markers;
    //   2. non-track pins (operator markers — no GPU fallback) fill next,
    //      nearest first; any beyond the budget are dropped outright;
    //   3. feed tracks (glyph vessels/aircraft) fill what remains, nearest
    //      first; ONLY the remainder demotes to the GPU dot layer.
    // Net effect: zoomed into a sparse harbour the few local vessels keep full
    // glyphs; a 4k-vessel fleet overview rides the GPU. Squared-degree
    // distance is fine here: it only ranks nearness.
    let overflowDropped = 0; // non-track pins over budget — not rendered at all
    let overflowDemoted = 0; // feed tracks over budget — rendered as GPU dots
    if (pointFrames.length > MAX_DOM_PINS) {
      let cLat = 0, cLon = 0;
      try {
        const c = map.getCenter();
        cLat = Number(c.lat);
        cLon = Number(c.lng);
      } catch { /* centre unavailable mid-style-swap — rank from 0,0 */ }
      const d2 = (f) => {
        const a = Number(f.lat) - cLat;
        const b = Number(f.lon) - cLon;
        return a * a + b * b;
      };
      const critical = [];
      const tracks = [];
      const others = [];
      for (const f of pointFrames) {
        if (isCasevacType(f.type) || isAlertType(f.type) || (alertUids && alertUids.has(f.uid))) {
          critical.push(f);
        } else if (isTrackFrame(f)) {
          tracks.push(f);
        } else {
          others.push(f);
        }
      }
      let room = Math.max(0, MAX_DOM_PINS - critical.length);
      if (others.length > room) {
        others.sort((x, y) => d2(x) - d2(y));
        overflowDropped = others.length - room;
        others.length = room;
      }
      room -= others.length;
      if (tracks.length > room) {
        tracks.sort((x, y) => d2(x) - d2(y));
        overflowDemoted = tracks.length - room;
        trackFrames = trackFrames.concat(tracks.slice(room));
        tracks.length = room;
      }
      pointFrames = critical.concat(others, tracks);
    }
    // Demoted glyph tracks must render as GPU dots above LOD_ZOOM — drives the
    // filter clear below. No demotions → the static filter stays untouched.
    const overflowDots = overflowDemoted > 0;
    setOverflowInfo(
      overflowDropped + overflowDemoted > 0
        ? {
            kept: pointFrames.length,
            total: pointFrames.length + overflowDropped + overflowDemoted,
          }
        : null
    );
    // Fill opacity priority: per-shape override > settings default > 20%.
    const fillPctFor = (uid) => {
      const o = Number(shapeOverrides[uid]);
      if (Number.isFinite(o) && o >= 10 && o <= 100) return o;
      const d = Number(settings.fillOpacity);
      return Number.isFinite(d) && d >= 10 && d <= 100 ? d : 20;
    };
    const { fc, labels } = toShapeData(shapeFrames, fillPctFor);

    const shapeJson = JSON.stringify(fc);
    if (shapeJson !== shapeJsonRef.current) {
      shapeJsonRef.current = shapeJson;
      shapeDataRef.current = fc;
      if (loadedRef.current) {
        ensureShapeLayers(map);
        map.getSource(SHAPE_SOURCE).setData(fc);
      } // else: applied by the 'load' handler
    }

    // Dense track feeds → GPU layer. setData on a GeoJSON source is cheap even
    // for thousands of points; no per-track DOM churn. Glyph frames are included
    // when they're meant to render as dots: low zoom, overflow demotion, or 3D
    // mode (where model-budget overflow falls back to dots at any zoom).
    const trackData = toTrackData(trackFrames, lowLod || overflowDots || use3dPlus, modeledUids);
    // Modeled members/markers (3D+) also get an invisible, pickable feature so
    // the GL label layer names them and box/lasso still finds them.
    if (use3dPlus) {
      for (const m of members ?? []) {
        if (!modeledUids.has(m.uid)) continue;
        trackData.features.push({
          type: 'Feature',
          geometry: {
            type: 'Point',
            coordinates: [Number(m.lastPoint.lon), Number(m.lastPoint.lat)],
          },
          properties: {
            uid: m.uid,
            label: m.callsign || m.uid,
            color: isStale(m.lastSeen) ? STANDBY_COLOR : teamColor(m.teamName, m.affiliation ?? 'Friendly'),
            air: 0,
            icon: 'dot',
            modeled: 1,
            priority: hashUidPriority(m.uid),
          },
        });
      }
      for (const f of frames) {
        if (isTrackFrame(f) || !modeledUids.has(f.uid)) continue;
        trackData.features.push({
          type: 'Feature',
          geometry: { type: 'Point', coordinates: [Number(f.lon), Number(f.lat)] },
          properties: {
            uid: f.uid,
            label: f.callsign || f.type || f.uid,
            color: f.iconColor || affiliationColor(f.affiliation),
            air: 0,
            icon: 'dot',
            modeled: 1,
            priority: hashUidPriority(f.uid),
          },
        });
      }
    }
    const trackJson = JSON.stringify(trackData);
    if (trackJson !== trackJsonRef.current) {
      trackJsonRef.current = trackJson;
      trackDataRef.current = trackData;
      if (loadedRef.current) {
        ensureTrackLayers(map);
        map.getSource(TRACK_SOURCE).setData(trackData);
      }
    }
    // The dot layer's static filter hides icon!=dot frames above LOD_ZOOM, so
    // overflow-demoted glyph tracks would vanish: clear the filter while any
    // demotions last and restore the baked expression when they end. 3D mode
    // clears it too — glyph tracks past the model budget must render as dots
    // (the modeled ones stay invisible via the opacity case regardless). The
    // ref skips redundant setFilter calls on every reconcile tick.
    const dotsForGlyphs = overflowDots || use3dPlus;
    if (loadedRef.current && dotFilterClearedRef.current !== dotsForGlyphs) {
      try {
        ensureTrackLayers(map);
        map.setFilter('tak-tracks-dot', dotsForGlyphs ? null : DOT_LAYER_FILTER);
        dotFilterClearedRef.current = dotsForGlyphs;
      } catch { /* layer unavailable mid-style-swap — retry next reconcile */ }
    }

    // Push the instance set to the 3D layer, skipping JSON-identical frames so
    // timeline scrubs over unchanged data don't thrash the instance matrices.
    if (modelLayerRef.current) {
      const msf = markerSizeFactor();
      const modelJson = JSON.stringify([modelInstances, msf]);
      if (modelJson !== modelJsonRef.current) {
        modelJsonRef.current = modelJson;
        modelLayerRef.current.update(modelInstances, { sizeFactor: msf });
      }
    }

    const casevacByUid = new Map((casevacs ?? []).map((r) => [r.uid, r]));
    // 3D+ members render as models (invisible dot feature carries their label);
    // their DOM pin would double-render, so they skip the pin path entirely.
    const pinMembers = use3dPlus ? (members ?? []).filter((m) => !modeledUids.has(m.uid)) : members;
    const pins = [...toPins(pinMembers, pointFrames, { alertUids, casevacByUid }), ...labels];
    // Flag pins belonging to an active emergency alert for the pulsing-red
    // treatment (included in the signature so the class survives rebuilds).
    if (alertUids && alertUids.size > 0) {
      for (const p of pins) if (alertUids.has(p.uid)) p.alert = true;
    }
    const live = markerMapRef.current;
    const seen = new Set();

    // Render distance: only pins inside the viewport + the Render distance
    // margin become DOM markers; offscreen ones drop out below (not in `seen`) and
    // re-materialize on the next moveend. The auto-fit further down still
    // sees the FULL pin set, so first-load framing is unaffected.
    const culled = viewBounds
      ? pins.filter((p) => inRenderDistance(p.lat, p.lon, viewBounds))
      : pins;

    for (const pin of culled) {
      seen.add(pin.id);
      const sig = pinSignature(pin);
      const existing = live.get(pin.id);
      if (existing) {
        existing.pin = pin; // keep context-menu data current
        if (existing.lon !== pin.lon || existing.lat !== pin.lat) {
          existing.marker.setLngLat([pin.lon, pin.lat]);
          existing.lon = pin.lon;
          existing.lat = pin.lat;
        }
        if (existing.sig !== sig) {
          // Look changed (colour/symbol/label/stale) — rebuild the element
          // contents in place. This no longer runs on mere position/time
          // updates (detail left out of the signature), so moving markers do
          // NOT rebuild their icon — the flicker fix.
          const fresh = buildMarkerEl(pin);
          const el = existing.marker.getElement();
          el.className = fresh.className;
          // Copy only our own inline props — MapLibre owns the root's
          // transform, and assigning cssText wholesale erases it, so the pin
          // jumps off its geographic point until the next map render (visible
          // as drift while rotating the map).
          el.style.width = fresh.style.width;
          el.style.height = fresh.style.height;
          el.innerHTML = fresh.innerHTML;
          existing.sig = sig;
        }
        // Keep the popup content live (coord/time) without rebuilding the icon.
        // Only the open popup is visible, so skip the work for closed ones.
        if (pin.detail) {
          const popup = existing.marker.getPopup();
          if (popup?.isOpen()) popup.setHTML(popupHtml(pin.detail));
        }
      } else {
        const el = buildMarkerEl(pin);
        // Right-click on the pin element: open the pin/shape context menu and
        // keep the event away from the map's own contextmenu handler. The
        // listener survives content refreshes (reconcile replaces innerHTML,
        // never the root element) and reads current pin data via the ref.
        el.addEventListener('contextmenu', (ev) => {
          ev.preventDefault();
          ev.stopPropagation();
          pinMenuRef.current?.(pin.id, ev);
        });
        // Billboard behaviour: markers stay upright and anchored to their
        // geographic point under any bearing/pitch (maplibregl.Marker
        // repositions on every render frame, including rotation).
        const marker = new maplibregl.Marker({
          element: el,
          anchor: 'center',
          rotationAlignment: 'viewport',
          pitchAlignment: 'viewport',
        }).setLngLat([pin.lon, pin.lat]);
        if (pin.detail) {
          marker.setPopup(
            new maplibregl.Popup({
              offset: 16,
              closeButton: false,
              className: 'tak-popup',
            }).setHTML(popupHtml(pin.detail))
          );
        }
        marker.addTo(map);
        live.set(pin.id, { marker, sig, lat: pin.lat, lon: pin.lon, pin });
      }
    }

    // Drop markers no longer present.
    for (const [id, entry] of live) {
      if (!seen.has(id)) {
        entry.marker.remove();
        live.delete(id);
      }
    }

    // One-time auto-fit to the fielded positions (skipped when a persisted
    // camera was restored).
    if (!fittedRef.current && pins.length > 0) {
      const bounds = new maplibregl.LngLatBounds();
      pins.forEach((p) => bounds.extend([p.lon, p.lat]));
      const fit = () =>
        map.fitBounds(bounds, { padding: { top: 90, bottom: 300, left: 90, right: 370 }, maxZoom: 13, duration: 0 });
      if (loadedRef.current) fit();
      else map.once('load', fit);
      fittedRef.current = true;
    }

    // Lift any air tracks (new or moved) to their current altitude projection.
    applyAltitudeRef.current?.();
  }, [members, markers, settings.fillOpacity, settings.renderDistanceKm, settings.markerSize, shapeOverrides, hiddenUids, alertUids, casevacs, viewBounds, viewEpoch, viewMode, modelsReady]);

  // Bulk-action feedback auto-clears. Every hook must sit ABOVE the failed
  // early-return below, or the skipped hooks crash React ("rendered fewer
  // hooks") the moment the map can't initialise.
  useEffect(() => {
    if (!bulkState) return undefined;
    const t = setTimeout(() => setBulkState(null), 3000);
    return () => clearTimeout(t);
  }, [bulkState]);

  if (failed) {
    return (
      <div
        className="operator__map"
        style={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          background: 'var(--surface-page, #0f1114)',
        }}
      >
        <div style={{ textAlign: 'center', fontFamily: 'var(--font-label, Lato), sans-serif' }}>
          <div style={{ letterSpacing: '2px', color: 'var(--ink-secondary, #c3c9cf)', fontSize: 13 }}>
            MAP UNAVAILABLE
          </div>
          <div style={{ marginTop: 6, color: 'var(--ink-muted, #8b929e)', fontSize: 12, maxWidth: 360 }}>
            WebGL is not available in this context — the roster and comms remain live.
          </div>
        </div>
      </div>
    );
  }

  const exitPlacement = () => {
    setDraft(null);
    setAddMode(false);
  };

  // ---- context menu actions ----

  const menuAddHere = () => {
    const m = menu;
    setMenu(null);
    const box = mapRef.current?.getContainer();
    const x = Math.min(Math.max(m.x, 12), Math.max(12, (box?.clientWidth ?? 600) - 252));
    const y = Math.min(Math.max(m.y, 12), Math.max(12, (box?.clientHeight ?? 400) - 262));
    setDraft({ id: Date.now(), lat: m.lat, lon: m.lon, x, y });
  };

  const menuCopyCoords = () => {
    const m = menu;
    setMenu(null);
    try {
      navigator.clipboard?.writeText(`${m.lat.toFixed(6)}, ${m.lon.toFixed(6)}`);
    } catch {
      /* clipboard unavailable (insecure context) */
    }
  };

  const menuCenterHere = () => {
    const o = menu.object;
    mapRef.current?.easeTo({ center: [o.lon, o.lat] });
    setMenu(null);
  };

  // "Edit…": the same inline form as placement, pre-filled from the pin and
  // submitted as PUT /api/markers/{uid}. The updated frame returns through
  // the normal CoT flow — closing the form is the only local effect.
  const menuEdit = () => {
    const m = menu;
    const o = m.object;
    setMenu(null);
    const box = mapRef.current?.getContainer();
    const x = Math.min(Math.max(m.x, 12), Math.max(12, (box?.clientWidth ?? 600) - 252));
    const y = Math.min(Math.max(m.y, 12), Math.max(12, (box?.clientHeight ?? 400) - 262));
    setDraft({
      id: Date.now(),
      uid: o.uid,
      name: o.label ?? '',
      type: baseMarkerType(o.type),
      lat: o.lat,
      lon: o.lon,
      x,
      y,
    });
  };

  const menuDelete = async (noun) => {
    const o = menu.object;
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete ${noun} ${o.label || o.uid} from the board?`))) return;
    setMenu(null);
    if (onDeleteMarker) onDeleteMarker(o.uid);
  };

  const menuDeleteCasevac = async () => {
    const o = menu.object;
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete CasEvac ${o.label || o.uid}?`))) return;
    setMenu(null);
    if (onDeleteCasevac) onDeleteCasevac(o.uid);
  };

  const menuCancelAlert = async () => {
    const o = menu.object;
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Cancel alert ${o.label || o.uid}?`))) return;
    setMenu(null);
    if (onCancelAlert) onCancelAlert(o.uid);
  };

  // Geofence actions. The fence overlay and the roster's Fences tab each keep
  // their own copy of the list, so mutations announce themselves on a window
  // event both listen for.
  const fencesChanged = () => window.dispatchEvent(new CustomEvent('fttak:geofences-changed'));

  const menuDeleteFence = async () => {
    const o = menu.object;
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete geofence ${o.label || o.id}?`))) return;
    setMenu(null);
    await deleteGeofence(o.id);
    fencesChanged();
  };

  const menuToggleFence = async () => {
    const o = menu.object;
    setMenu(null);
    // The GL feature only carries id/name/active — fetch the full record so
    // the PUT doesn't clobber trigger/radius.
    const list = await getGeofences();
    const g = Array.isArray(list) ? list.find((x) => x.id === o.id) : null;
    if (!g) return;
    const patch = { name: g.name, trigger: g.trigger, active: g.active === false };
    if (g.shape !== 'polygon' && g.radiusMeters > 0) patch.radiusMeters = Math.round(g.radiusMeters);
    await updateGeofence(g.id, patch);
    fencesChanged();
  };

  // Video feed actions. The VideoTool owns the player and the right-side
  // editor; the menu addresses it by uid over the window-event bus (same
  // decoupling as 'fttak:create-at').
  const menuWatchVideo = () => {
    const o = menu.object;
    setMenu(null);
    window.dispatchEvent(new CustomEvent('fttak:video-watch', { detail: { uid: o.uid } }));
  };

  const menuEditVideo = () => {
    const o = menu.object;
    setMenu(null);
    window.dispatchEvent(new CustomEvent('fttak:video-edit', { detail: { uid: o.uid } }));
  };

  const menuDeleteVideo = async () => {
    const o = menu.object;
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete video feed ${o.label || o.uid}?`))) return;
    setMenu(null);
    // The pin only carries the CoT uid — resolve it to the stream record.
    const list = await getVideos();
    const v = Array.isArray(list) ? list.find((x) => x.uid === o.uid) : null;
    if (v) {
      await deleteVideo(v.id);
      window.dispatchEvent(new CustomEvent('fttak:videos-changed'));
    }
  };

  const setShapeOpacity = (uid, pct) => {
    setShapeOverrides((prev) => {
      const next = { ...prev, [uid]: pct };
      try {
        localStorage.setItem(SHAPE_OPACITY_KEY, JSON.stringify(next));
      } catch {
        /* storage unavailable — override stays session-local */
      }
      return next;
    });
  };

  // ---- re-broadcast / send-to-contact (POST /api/cot/{uid}/send) ----

  const onlineContacts = [
    ...new Set(
      (members ?? [])
        .filter((m) => !isStale(m.lastSeen) && String(m.callsign ?? '').trim())
        .map((m) => m.callsign.trim())
    ),
  ].sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' }));

  const menuSend = async (callsign) => {
    const current = menu;
    setSendOpen(false);
    setSendState(null);
    const res = await sendCot(current.object.uid, callsign);
    if (res.ok) {
      setSendState({ ok: true, label: callsign ? `SENT → ${callsign}` : 'SENT TO ALL' });
      // Brief success feedback, then close — unless another menu replaced us.
      setTimeout(() => setMenu((m) => (m === current ? null : m)), 1100);
    } else {
      setSendState({ ok: false, label: 'SEND FAILED' });
    }
  };

  const menuAddToMission = async (name) => {
    const current = menu;
    setMissionOpen(false);
    setSendState(null);
    const res = await addMissionItems(name, [current.object.uid]);
    if (res.ok) {
      setSendState({ ok: true, label: `ADDED → ${name}` });
      if (onMissionsChanged) onMissionsChanged();
      setTimeout(() => setMenu((m) => (m === current ? null : m)), 1100);
    } else {
      setSendState({ ok: false, label: 'ADD FAILED' });
    }
  };

  const missionNames = (missions ?? []).map((m) => m.name);

  // Broadcast / Send-to / Add-to-mission block shared by pin and shape menus.
  const sendActions = (
    <>
      <button type="button" className="map-menu__item" onClick={() => menuSend(null)}>
        Broadcast
      </button>
      <button
        type="button"
        className="map-menu__item"
        onClick={() => {
          setMissionOpen(false);
          setSendOpen((v) => !v);
        }}
      >
        Send to…
      </button>
      {sendOpen && (
        <div className="map-menu__contacts">
          {onlineContacts.length === 0 ? (
            <div className="map-menu__none">No online contacts</div>
          ) : (
            onlineContacts.map((cs) => (
              <button
                key={cs}
                type="button"
                className="map-menu__item map-menu__item--contact"
                onClick={() => menuSend(cs)}
              >
                {cs}
              </button>
            ))
          )}
        </div>
      )}
      <button
        type="button"
        className="map-menu__item"
        onClick={() => {
          setSendOpen(false);
          setMissionOpen((v) => !v);
        }}
      >
        Add to mission ›
      </button>
      {missionOpen && (
        <div className="map-menu__contacts">
          {missionNames.length === 0 ? (
            <div className="map-menu__none">No missions</div>
          ) : (
            missionNames.map((n) => (
              <button
                key={n}
                type="button"
                className="map-menu__item map-menu__item--contact"
                onClick={() => menuAddToMission(n)}
              >
                {n}
              </button>
            ))
          )}
        </div>
      )}
      {sendState && (
        <div className={`map-menu__feedback ${sendState.ok ? '' : 'map-menu__feedback--fail'}`}>
          {sendState.label}
        </div>
      )}
    </>
  );

  // Switch the base/source layer from the Layers panel (reuses the BasemapControl
  // engine; its own icon buttons are hidden in favour of this panel).
  const selectLayer = (id) => {
    baseCtrlRef.current?.activate(id);
    try {
      localStorage.setItem(BASE_KEY, id);
    } catch {
      /* storage disabled */
    }
    setActiveBase(id);
    // With terrain on, the base map is draped into a render texture that
    // MapLibre caches — just toggling layer visibility leaves the old imagery
    // on the terrain. Re-apply the terrain to force a re-drape, then repaint.
    const m = mapRef.current;
    if (m) {
      try {
        if (m.getTerrain()) {
          m.setTerrain(null);
          m.setTerrain({ source: TERRAIN_SOURCE, exaggeration: TERRAIN_EXAGGERATION });
        }
      } catch { /* style mid-swap */ }
      m.triggerRepaint();
    }
  };

  // 3D terrain is a global VIEW MODE (imagery draped over real elevation), not
  // an overlay — route through the single mode setter so the map button, this
  // checkbox, the model layer and persistence all stay consistent. Turning
  // terrain off always drops back to 2D; turning it on keeps 3D+ if active.
  const setTerrain3d = (on) => {
    setMapModeRef.current?.(on ? (viewModeRef.current === '3dplus' ? '3dplus' : '3d') : '2d');
  };
  // (The 'terrain'-event sync effect that backs this checkbox lives above the
  // failed early-return with the other hooks — see the hooks-order rule there.)

  // Map Studio 3D buildings overlay (combines with any 2D/3D/3D+ mode). AUTO
  // mode is driven by the effect near the top; the handlers below are MANUAL
  // actions — each flips out of AUTO into a sticky set (persistence + the live
  // layers are handled by the persist effect + applyBuildings).
  const packagesForView = () => {
    const names = studioPackages.map((p) => p.name);
    try {
      const b = mapRef.current?.getBounds?.();
      if (!b) return names;
      const vp = [b.getWest(), b.getSouth(), b.getEast(), b.getNorth()];
      const hit = studioPackages.filter((p) => !p.bounds || bboxIntersects(p.bounds, vp)).map((p) => p.name);
      return hit.length ? hit : names;
    } catch { return names; }
  };

  // Checkbox: turn the overlay on/off (MANUAL).
  const toggleBuildings = () => {
    const on = !buildingsOn;
    const names = buildingsPkgs.length ? buildingsPkgs : packagesForView();
    appliedBuildingsRef.current = on ? names : [];
    setBuildingsAuto(false);
    setBuildingsOn(on);
    setBuildingsPkgs(names);
    applyBuildings(mapRef.current, on ? names : []);
  };

  // Multi-select a package (MANUAL, sticky across pan/zoom).
  const toggleBuildingPkg = (name) => {
    const names = buildingsPkgs.includes(name)
      ? buildingsPkgs.filter((n) => n !== name)
      : [...buildingsPkgs, name];
    appliedBuildingsRef.current = names;
    setBuildingsAuto(false);
    setBuildingsOn(names.length > 0);
    setBuildingsPkgs(names);
    applyBuildings(mapRef.current, names);
  };

  // Hand control back to AUTO — the effect re-syncs to mode + viewport.
  const enableBuildingsAuto = () => {
    appliedBuildingsRef.current = ['__force__']; // force the AUTO effect to re-apply
    setBuildingsAuto(true);
  };

  // Does a package's bounds cover the current viewport? (re-evaluated each
  // render; viewEpoch bumps on moveend so the "in view" tags stay live.)
  const pkgInView = (p) => {
    if (!p.bounds) return false;
    try {
      const b = mapRef.current?.getBounds?.();
      if (!b) return false;
      return bboxIntersects(p.bounds, [b.getWest(), b.getSouth(), b.getEast(), b.getNorth()]);
    } catch { return false; }
  };

  // Select all / clear all packages (MANUAL). "All" shows every package's
  // buildings at once regardless of the view.
  const setAllBuildingPkgs = () => {
    const all = studioPackages.map((p) => p.name);
    const names = buildingsPkgs.length === all.length ? [] : all;
    appliedBuildingsRef.current = names;
    setBuildingsAuto(false);
    setBuildingsOn(names.length > 0);
    setBuildingsPkgs(names);
    applyBuildings(mapRef.current, names);
  };

  // Overlay rows (Layers panel): checkbox toggles visibility, slider sets
  // raster opacity; both persist and apply to the live layer immediately.
  const patchOverlay = (id, patch) => {
    setOverlays((prev) => {
      const cur = prev[id] ?? { on: false, opacity: 100 };
      const next = { ...prev, [id]: { ...cur, ...patch } };
      const m = mapRef.current;
      try {
        m?.setLayoutProperty(`ovl-${id}`, 'visibility', next[id].on ? 'visible' : 'none');
        m?.setPaintProperty(`ovl-${id}`, 'raster-opacity', next[id].opacity / 100);
      } catch {
        /* layer missing (bad source) — state still tracks intent */
      }
      try {
        localStorage.setItem(OVERLAY_KEY, JSON.stringify(next));
      } catch {
        /* storage disabled */
      }
      // Imported image overlays share state server-side (every operator sees
      // the same enabled/opacity), so mirror the patch to the API and tell the
      // other surfaces (roster OVERLAYS tab) about it.
      if (id.startsWith('img-')) {
        updateImageOverlay(id.slice(4), { enabled: next[id].on, opacityPct: next[id].opacity });
        window.dispatchEvent(new CustomEvent('fttak:overlays-changed', {
          detail: { id: id.slice(4), patch: { enabled: next[id].on, opacityPct: next[id].opacity } },
        }));
      }
      return next;
    });
  };

  const removeImageOverlay = async (o) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete image overlay ${o.name}?`))) return;
    await deleteImageOverlay(o.id);
    const m = mapRef.current;
    try {
      if (m?.getLayer(`ovl-img-${o.id}`)) m.removeLayer(`ovl-img-${o.id}`);
      if (m?.getSource(`src-img-${o.id}`)) m.removeSource(`src-img-${o.id}`);
    } catch { /* already gone */ }
    setImageOverlays((prev) => prev.filter((x) => x.id !== o.id));
    window.dispatchEvent(new CustomEvent('fttak:overlays-changed', { detail: { id: o.id, removed: true } }));
  };

  // Live EUD positions are never bulk-deletable (same rule as the pin menu).
  const deletableSelection = () => {
    const out = new Set();
    const pinUids = new Set();
    for (const entry of markerMapRef.current.values()) {
      const p = entry.pin;
      if (!p?.uid) continue;
      pinUids.add(p.uid);
      if (!selected.has(p.uid)) continue;
      // Video pins are backed by a VideoStream record — bulk-deleting just the
      // CoT would leave the feed claiming "on map"; manage them via the feed
      // menu (Delete feed) instead, like EUDs are excluded here.
      if (p.kind === 'video') continue;
      const isEud = p.kind === 'member' || String(p.type ?? '').startsWith('a-f-G-U');
      if (!isEud) out.add(p.uid);
    }
    // GPU track dots selected by box/lasso have no DOM marker entry — resolve
    // their uids against the raw frames (feed tracks are a-.-[AS], never EUD,
    // but keep the same type guard anyway).
    for (const f of markers ?? []) {
      if (!f?.uid || pinUids.has(f.uid) || !selected.has(f.uid)) continue;
      if (!String(f.type ?? '').startsWith('a-f-G-U')) out.add(f.uid);
    }
    return [...out];
  };

  const bulkDelete = async () => {
    const uids = deletableSelection();
    if (uids.length === 0) {
      setBulkState({ ok: false, label: 'Nothing deletable selected (live EUDs are protected)' });
      return;
    }
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete ${uids.length} selected object${uids.length === 1 ? '' : 's'} from the board?`))) return;
    let ok = 0;
    for (const uid of uids) {
      try {
        await onDeleteMarker?.(uid);
        ok += 1;
      } catch {
        /* keep deleting the rest */
      }
    }
    setBulkState({ ok: true, label: `Deleted ${ok}/${uids.length}` });
    setSelected(new Set());
  };

  const bulkAddToMission = async (name) => {
    if (!name || selected.size === 0) return;
    const res = await addMissionItems(name, [...selected]);
    if (res.ok) {
      setBulkState({ ok: true, label: `Added ${res.body?.added ?? selected.size} → ${name}` });
      onMissionsChanged?.();
    } else {
      setBulkState({ ok: false, label: res.body?.error || 'Add to mission failed' });
    }
  };

  // Re-broadcast every selected object, or send them all to one contact —
  // the bulk form of the pin menu's Broadcast / Send to… actions.
  const bulkSend = async (callsign) => {
    if (selected.size === 0) return;
    const uids = [...selected];
    let ok = 0;
    for (const uid of uids) {
      const res = await sendCot(uid, callsign);
      if (res.ok) ok += 1;
    }
    const dest = callsign ? ` → ${callsign}` : ' to all';
    setBulkState(ok === uids.length
      ? { ok: true, label: `Sent ${ok}${dest}` }
      : { ok: false, label: `Sent ${ok}/${uids.length}${dest}` });
  };

  const shapeMenuPct = menu?.object?.kind === 'shape'
    ? (Number.isFinite(Number(shapeOverrides[menu.object.uid]))
        ? Number(shapeOverrides[menu.object.uid])
        : settings.fillOpacity)
    : null;

  return (
    <>
      <div className="operator__map" ref={containerRef} />

      {/* Left tool rail — one home for map interaction (the mockup). */}
      <div className="map-rail">
        <button
          type="button"
          className={`map-rail__tool ${layersOpen ? 'map-rail__tool--active' : ''}`}
          onClick={() => toggleLayers()}
          title="Layers"
          aria-label="Layers"
        >
          🗂
        </button>
        <div className="map-rail__sep" />
        <button
          type="button"
          className={`map-rail__tool ${addMode ? 'map-rail__tool--active' : ''}`}
          onClick={() => {
            setAddMode((v) => !v);
            setDraft(null);
          }}
          title="Add marker (click the map to place)"
          aria-label="Add marker"
        >
          ✛
        </button>
        <MapLegend />
        <MapSettings />
        <div className="map-rail__sep" />
        <MapDrawTools map={styleLoaded ? mapRef.current : null} />
        <FocusAreaTool map={styleLoaded ? mapRef.current : null} />
        <ElevationTool map={styleLoaded ? mapRef.current : null} />
        <VideoTool
          map={styleLoaded ? mapRef.current : null}
          missionNames={missionNames}
          onMissionsChanged={onMissionsChanged}
        />
        <button
          type="button"
          className="map-rail__tool"
          onClick={() => window.dispatchEvent(new CustomEvent('fttak:open-studio'))}
          title="Map Studio — generate &amp; package vector maps (opens in the roster)"
          aria-label="Map Studio"
        >
          🗺
        </button>
        <div className="map-rail__sep" />
        <button
          type="button"
          className={`map-rail__tool ${selectMode === 'box' ? 'map-rail__tool--active' : ''}`}
          onClick={() => {
            setSelectMode((m) => (m === 'box' ? null : 'box'));
            setAddMode(false);
            setDraft(null);
          }}
          title="Box select — drag a rectangle around objects"
          aria-label="Box select"
        >
          ⬚
        </button>
        <button
          type="button"
          className={`map-rail__tool ${selectMode === 'lasso' ? 'map-rail__tool--active' : ''}`}
          onClick={() => {
            setSelectMode((m) => (m === 'lasso' ? null : 'lasso'));
            setAddMode(false);
            setDraft(null);
          }}
          title="Lasso select — draw freehand around objects"
          aria-label="Lasso select"
        >
          ◌
        </button>
      </div>

      {selectMode && (
        <div className="map-rail__hint">
          {selectMode === 'area' ? 'Drag the area to download for offline use'
            : selectMode === 'box' ? 'Drag a rectangle around objects' : 'Draw around objects'} · Esc cancels
        </div>
      )}

      {selected.size > 0 && (
        <div className="select-bar">
          <b>{selected.size} SELECTED</b>
          <button type="button" className="btn btn--sm" onClick={() => bulkSend(null)}>
            Broadcast
          </button>
          <select
            className="select-bar__mission"
            value=""
            onChange={(e) => bulkSend(e.target.value)}
            aria-label="Send selected to contact"
            disabled={onlineContacts.length === 0}
            title={onlineContacts.length === 0 ? 'No online contacts' : undefined}
          >
            <option value="" disabled>
              Send to…
            </option>
            {onlineContacts.map((cs) => (
              <option key={cs} value={cs}>{cs}</option>
            ))}
          </select>
          <button type="button" className="btn btn--sm" onClick={bulkDelete}>
            Delete
          </button>
          <select
            className="select-bar__mission"
            value=""
            onChange={(e) => bulkAddToMission(e.target.value)}
            aria-label="Add selected to mission"
          >
            <option value="" disabled>
              Add to mission…
            </option>
            {(missions ?? []).map((m) => {
              const nm = typeof m === 'string' ? m : m?.name;
              return nm ? <option key={nm} value={nm}>{nm}</option> : null;
            })}
          </select>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setSelected(new Set())}>
            Clear
          </button>
          {bulkState && (
            <span className={bulkState.ok ? 'select-bar__ok' : 'select-bar__err'}>{bulkState.label}</span>
          )}
        </div>
      )}

      {addMode && !draft && <div className="map-rail__hint">Click the map to place a marker</div>}
      {placeGateway && (
        <div className="map-rail__hint">Click the map to place {placeGateway.name} — Esc cancels</div>
      )}
      {moveFor && (
        <div className="map-rail__hint">
          Click the map to move {moveFor.label} — Esc cancels
        </div>
      )}

      {/* Budget feedback: one chip, never two. Overflow (global DOM budget,
          nearest-to-centre kept) wins over the low-zoom LOD text when both
          apply. Offset below the selection/add hints (same styling) so the
          chips never overlap. */}
      {(overflowInfo || lodSuppressed > 0) && (
        <div className="map-rail__hint" style={{ top: 92 }}>
          {overflowInfo
            ? `Showing nearest ${overflowInfo.kept} of ${overflowInfo.total} markers — zoom in for detail`
            : `Zoom in to load ${lodSuppressed} more markers`}
        </div>
      )}

      {/* Layers slide-out: base maps + server map sources, in one place. */}
      {layersOpen && (
        <div className="layers-panel">
          <div className="layers-panel__head">
            <h3>Layers</h3>
            <button type="button" className="layers-panel__close" onClick={() => toggleLayers(false)} aria-label="Close">
              ✕
            </button>
          </div>
          <div className="layers-panel__hint">Base map + your ATAK map sources, in one place.</div>

          <div className="layers-grp">
            <div className="layers-grp__label">Base map</div>
            {BASEMAPS.map((b) => (
              <button
                key={b.id}
                type="button"
                className={`layer-opt ${activeBase === b.id ? 'layer-opt--sel' : ''}`}
                onClick={() => selectLayer(b.id)}
              >
                <span className="layer-opt__ic">{b.icon}</span>
                {b.label}
                <span className="layer-opt__rad" />
              </button>
            ))}
          </div>

          <div className="layers-grp">
            <div className="layers-grp__label">Terrain</div>
            <div className={`layer-src ${viewMode !== '2d' ? 'layer-src--on' : ''}`}>
              <input
                type="checkbox"
                checked={viewMode !== '2d'}
                onChange={() => setMapModeRef.current?.(viewMode === '2d' ? '3d' : '2d')}
                aria-label="Toggle 3D terrain"
              />
              <span className="layer-src__name" title="Drape the base map over real elevation">
                3D Terrain
              </span>
              <span style={{ flex: 1 }} />
              <span className="layer-opt__tag">elevation</span>
            </div>
            <div className={`layer-src ${viewMode === '3dplus' ? 'layer-src--on' : ''}`}>
              <input
                type="checkbox"
                checked={viewMode === '3dplus'}
                onChange={() => setMapModeRef.current?.(viewMode === '3dplus' ? '3d' : '3dplus')}
                aria-label="Toggle 3D models for all objects (3D+)"
              />
              <span
                className="layer-src__name"
                title="Render units and markers as 3D models too (enables 3D terrain)"
              >
                3D Models (3D+)
              </span>
              <span style={{ flex: 1 }} />
              <span className="layer-opt__tag">3D+</span>
            </div>
            <div className="layers-panel__hint">
              Drapes any base map over real elevation. Pairs with satellite or topo.
              In 3D, aircraft and vessels render as 3D models; 3D+ models units and markers too.
            </div>
            {isAdminUser && (
              <button
                type="button"
                className="btn btn--sm"
                style={{ width: '100%', marginTop: 8 }}
                title="Download this area's elevation (DEM) tiles so 3D terrain works offline — and package it for ATAK"
                onClick={() => {
                  toggleLayers(false);
                  setAddMode(false);
                  setDraft(null);
                  setAreaSource('terrarium'); // the DEM tile-proxy source id (TileProxyEndpoints alias)
                  setSelectMode('area');
                }}
              >
                ⤓ Save terrain offline — drag a box
              </button>
            )}
          </div>

          <div className="layers-grp">
            <div className="layers-grp__label">3D Buildings</div>
            {studioPackages.length === 0 ? (
              <div className="layers-panel__hint">
                No vector packages yet — build one in Map Studio (the 🗺 map-rail tool) first.
              </div>
            ) : (
              <>
                <div className={`layer-src ${buildingsOn ? 'layer-src--on' : ''}`}>
                  <input
                    type="checkbox"
                    checked={buildingsOn}
                    onChange={toggleBuildings}
                    aria-label="Toggle 3D buildings"
                  />
                  <span className="layer-src__name" title="Extruded building footprints from Map Studio packages">
                    3D Buildings
                  </span>
                  <span style={{ flex: 1 }} />
                  <button
                    type="button"
                    className={`bldg-mode ${buildingsAuto ? 'bldg-mode--auto' : ''}`}
                    onClick={enableBuildingsAuto}
                    title={buildingsAuto
                      ? 'Auto: on in 3D, follows the area you’re viewing'
                      : 'Manual selection — click to follow the view again'}
                    aria-pressed={buildingsAuto}
                  >
                    {buildingsAuto ? 'AUTO' : 'MANUAL'}
                  </button>
                  <span className="layer-opt__tag">vector</span>
                </div>
                {studioPackages.length > 1 && (
                  <div className="bldg-pkgs">
                    <div className="bldg-pkgs__head">
                      <span>Packages · {buildingsPkgs.length}/{studioPackages.length}</span>
                      <button type="button" className="bldg-all" onClick={setAllBuildingPkgs}>
                        {buildingsPkgs.length === studioPackages.length ? 'Clear all' : 'Select all'}
                      </button>
                    </div>
                    {studioPackages.map((p) => (
                      <label key={p.name} className={`bldg-pkg ${buildingsPkgs.includes(p.name) ? 'bldg-pkg--on' : ''}`}>
                        <input
                          type="checkbox"
                          checked={buildingsPkgs.includes(p.name)}
                          onChange={() => toggleBuildingPkg(p.name)}
                          aria-label={`3D buildings: ${p.name}`}
                        />
                        <span className="bldg-pkg__name">{p.name}</span>
                        {pkgInView(p) && <span className="bldg-pkg__near" title="covers the current view">in view</span>}
                      </label>
                    ))}
                  </div>
                )}
                <div className="layers-panel__hint">
                  {buildingsAuto
                    ? 'Auto: buildings show in 3D/3D+ for the area you’re viewing. Tick packages to pick your own set.'
                    : 'Manual: your set stays put as you pan — hit AUTO to follow the view again.'}
                </div>
              </>
            )}
          </div>

          {mapSources.length > 0 && (
            <div className="layers-grp">
              <div className="layers-grp__label">Map sources · from server</div>
              {mapSources.map((s) => {
                const st = overlays[s.id] ?? { on: false, opacity: 100 };
                return (
                  <div key={s.id} className={`layer-src ${st.on ? 'layer-src--on' : ''}`}>
                    <input
                      type="checkbox"
                      checked={st.on}
                      onChange={() => patchOverlay(s.id, { on: !st.on })}
                      aria-label={`Toggle ${s.name}`}
                    />
                    <span className="layer-src__name" title={s.name}>{s.name}</span>
                    <span className="layer-opt__tag">{s.type}</span>
                    <input
                      type="range"
                      min="10"
                      max="100"
                      value={st.opacity}
                      disabled={!st.on}
                      onChange={(e) => patchOverlay(s.id, { opacity: Number(e.target.value) })}
                      aria-label={`${s.name} opacity`}
                    />
                  </div>
                );
              })}
            </div>
          )}

          {imageOverlays.length > 0 && (
            <div className="layers-grp">
              <div className="layers-grp__label">Image overlays · imported KMZ</div>
              {imageOverlays.map((o) => {
                const key = `img-${o.id}`;
                const st = overlays[key] ?? { on: !!o.enabled, opacity: o.opacityPct ?? 70 };
                return (
                  <div key={o.id} className={`layer-src ${st.on ? 'layer-src--on' : ''}`}>
                    <input
                      type="checkbox"
                      checked={st.on}
                      onChange={() => patchOverlay(key, { on: !st.on })}
                      aria-label={`Toggle ${o.name}`}
                    />
                    <span className="layer-src__name" title={o.name}>{o.name}</span>
                    <span className="layer-opt__tag">KMZ</span>
                    <input
                      type="range"
                      min="10"
                      max="100"
                      value={st.opacity}
                      disabled={!st.on}
                      onChange={(e) => patchOverlay(key, { opacity: Number(e.target.value) })}
                      aria-label={`${o.name} opacity`}
                    />
                    {isAdminUser && (
                      <button
                        type="button"
                        className="layers-panel__close"
                        title={`Delete overlay ${o.name}`}
                        aria-label={`Delete overlay ${o.name}`}
                        onClick={() => removeImageOverlay(o)}
                      >
                        ✕
                      </button>
                    )}
                  </div>
                );
              })}
            </div>
          )}

          {(offlineLayers.length > 0 || isAdminUser) && (
            <div className="layers-grp">
              <div className="layers-grp__label">Offline maps · stored on this server</div>
              {offlineLayers.map((l) => {
                const key = `off-${l.id}`;
                const st = overlays[key] ?? { on: false, opacity: 100 };
                return (
                  <div key={l.id} className={`layer-src ${st.on ? 'layer-src--on' : ''}`}>
                    <input
                      type="checkbox"
                      checked={st.on}
                      onChange={() => patchOverlay(key, { on: !st.on })}
                      aria-label={`Toggle ${l.name}`}
                    />
                    <span className="layer-src__name" title={l.name}>{l.name}</span>
                    <span className="layer-opt__tag">z{l.minZoom}–{l.maxZoom}</span>
                    <input
                      type="range"
                      min="10"
                      max="100"
                      value={st.opacity}
                      disabled={!st.on}
                      onChange={(e) => patchOverlay(key, { opacity: Number(e.target.value) })}
                      aria-label={`${l.name} opacity`}
                    />
                  </div>
                );
              })}
              {offlineLayers.length === 0 && (
                <div className="layers-panel__hint">No offline maps on the server yet.</div>
              )}
              {isAdminUser && (
                <button
                  type="button"
                  className="btn btn--sm"
                  style={{ width: '100%', marginTop: 6 }}
                  onClick={() => {
                    toggleLayers(false);
                    setAddMode(false);
                    setDraft(null);
                    setAreaSource(null); // pick any source in the form (defaults to OSM)
                    setSelectMode('area');
                  }}
                >
                  ⤓ Download new area — drag a box on the map
                </button>
              )}
            </div>
          )}

          <a className="layers-panel__add" href="/admin/mapsources">＋ Add source · Admin → Map Sources</a>
        </div>
      )}


      {areaDraft && <AreaDownloadForm area={areaDraft} defaultSource={areaSource} onClose={() => setAreaDraft(null)} />}

      {draft && (
        <MarkerForm key={draft.id} draft={draft} onClose={exitPlacement} onDone={exitPlacement} />
      )}

      {menu && (
        <div className="map-menu" ref={menuElRef} style={{ left: menu.x, top: menu.y }}>
          {/* Object section (the hit pin or topmost shape), when present. */}
          {menu.object?.kind === 'pin' && (
            <>
              <div className="map-menu__head">{menu.object.label || menu.object.uid}</div>
              <button type="button" className="map-menu__item" onClick={menuCenterHere}>
                Center here
              </button>
              {sendActions}
              {menu.object.deletable && (
                <>
                  <button type="button" className="map-menu__item" onClick={menuEdit}>
                    Edit…
                  </button>
                  <button
                    type="button"
                    className="map-menu__item"
                    onClick={() => {
                      setMoveFor({ uid: menu.object.uid, label: menu.object.label || menu.object.uid });
                      setAddMode(false);
                      setMenu(null);
                      // Tell other tools a map-click mode is armed, so e.g. the
                      // video editor's "Pick on map" doesn't also eat the click.
                      window.dispatchEvent(new CustomEvent('fttak:map-mode-armed'));
                    }}
                  >
                    ✥ Move
                  </button>
                  <button
                    type="button"
                    className="map-menu__item map-menu__item--danger"
                    onClick={() => menuDelete('marker')}
                  >
                    Delete marker
                  </button>
                </>
              )}
            </>
          )}
          {menu.object?.kind === 'casevac' && (
            <>
              <div className="map-menu__head">MEDEVAC · {menu.object.label || menu.object.uid}</div>
              <button type="button" className="map-menu__item" onClick={menuCenterHere}>
                Center here
              </button>
              {/* Casevacs are stored CoT — the same re-broadcast the pin/shape
                  menus use works; menuSend shows the SENT/SEND FAILED cue and
                  auto-closes (the feedback div lives in sendActions, so this
                  block renders its own). */}
              <button type="button" className="map-menu__item" onClick={() => menuSend(null)}>
                ⇡ Broadcast to all
              </button>
              {sendState && (
                <div className={`map-menu__feedback ${sendState.ok ? '' : 'map-menu__feedback--fail'}`}>
                  {sendState.label}
                </div>
              )}
              <button
                type="button"
                className="map-menu__item map-menu__item--danger"
                onClick={menuDeleteCasevac}
              >
                Delete CasEvac
              </button>
            </>
          )}
          {menu.object?.kind === 'alert' && (
            <>
              <div className="map-menu__head">EMERGENCY · {menu.object.label || menu.object.uid}</div>
              <button type="button" className="map-menu__item" onClick={menuCenterHere}>
                Center here
              </button>
              <button
                type="button"
                className="map-menu__item map-menu__item--danger"
                onClick={menuCancelAlert}
              >
                Cancel alert
              </button>
            </>
          )}
          {menu.object?.kind === 'video' && (
            <>
              <div className="map-menu__head">VIDEO · {menu.object.label || menu.object.uid}</div>
              <button type="button" className="map-menu__item" onClick={menuWatchVideo}>
                ▶ Watch
              </button>
              <button type="button" className="map-menu__item" onClick={menuCenterHere}>
                Center here
              </button>
              <button
                type="button"
                className="map-menu__item"
                onClick={() => {
                  window.dispatchEvent(new CustomEvent('fttak:video-place', { detail: { uid: menu.object.uid } }));
                  setMenu(null);
                }}
              >
                ✥ Move
              </button>
              {sendActions}
              <button type="button" className="map-menu__item" onClick={menuEditVideo}>
                Edit feed…
              </button>
              <button
                type="button"
                className="map-menu__item map-menu__item--danger"
                onClick={menuDeleteVideo}
              >
                Delete feed
              </button>
            </>
          )}
          {menu.object?.kind === 'fence' && (
            <>
              <div className="map-menu__head">GEOFENCE · {menu.object.label || menu.object.id}</div>
              <button type="button" className="map-menu__item" onClick={menuToggleFence}>
                {menu.object.active ? 'Disable fence' : 'Enable fence'}
              </button>
              <button
                type="button"
                className="map-menu__item map-menu__item--danger"
                onClick={menuDeleteFence}
              >
                Delete geofence
              </button>
            </>
          )}
          {menu.object?.kind === 'shape' && (
            <>
              <div className="map-menu__head">{menu.object.label || menu.object.uid}</div>
              {sendActions}
              <div className="map-menu__slider">
                <span className="map-menu__slider-label">Shape opacity · {shapeMenuPct}%</span>
                <input
                  className="range"
                  type="range"
                  min={10}
                  max={100}
                  step={5}
                  value={shapeMenuPct}
                  onChange={(e) => setShapeOpacity(menu.object.uid, Number(e.target.value))}
                />
              </div>
              <button
                type="button"
                className="map-menu__item map-menu__item--danger"
                onClick={() => menuDelete('shape')}
              >
                Delete shape
              </button>
            </>
          )}

          {/* Map section — always available, even on top of an object. */}
          {menu.object && <div className="map-menu__divider" />}
          <button type="button" className="map-menu__item" onClick={menuAddHere}>
            Add marker here
          </button>
          {/* Create-at-location: handled by MapDrawTools via a window event so
              the menu needs no coupling to its form state. */}
          <button
            type="button"
            className="map-menu__item"
            onClick={() => {
              window.dispatchEvent(new CustomEvent('fttak:create-at', {
                detail: { kind: 'casevac', lat: menu.lat, lon: menu.lon },
              }));
              setMenu(null);
            }}
          >
            Place CasEvac here
          </button>
          <button
            type="button"
            className="map-menu__item"
            onClick={() => {
              window.dispatchEvent(new CustomEvent('fttak:create-at', {
                detail: { kind: 'geofence', lat: menu.lat, lon: menu.lon },
              }));
              setMenu(null);
            }}
          >
            Draw geofence here
          </button>
          <button
            type="button"
            className="map-menu__item"
            onClick={() => {
              window.dispatchEvent(new CustomEvent('fttak:create-at', {
                detail: { kind: 'rectangle', lat: menu.lat, lon: menu.lon },
              }));
              setMenu(null);
            }}
          >
            Draw rectangle here
          </button>
          <button
            type="button"
            className="map-menu__item"
            onClick={() => {
              window.dispatchEvent(new CustomEvent('fttak:create-at', {
                detail: { kind: 'ellipse', lat: menu.lat, lon: menu.lon },
              }));
              setMenu(null);
            }}
          >
            Draw ellipse here
          </button>
          <button
            type="button"
            className="map-menu__item"
            onClick={() => {
              window.dispatchEvent(new CustomEvent('fttak:create-at', {
                detail: { kind: 'video', lat: menu.lat, lon: menu.lon },
              }));
              setMenu(null);
            }}
          >
            Place video feed here
          </button>
          <button type="button" className="map-menu__item" onClick={menuCopyCoords}>
            Copy coordinates
          </button>
        </div>
      )}
    </>
  );
}
