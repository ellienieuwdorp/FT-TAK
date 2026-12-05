// REST data layer for the FrostTak.Api backend. All endpoints live under
// /api (proxied by Vite in dev, nginx in docker) and speak camelCase JSON.
//
// Two primitives mirror the FT-ESS frontend exactly:
//   getJson  — returns null on any failure (an offline/partial backend is an
//              expected state; callers render empty states / keep last data).
//   sendJson — resolves to { ok, status, body } so mutation callers can surface
//              the { error } a 400 validation failure returns.

const BASE = '/api';
const TOKEN_KEY = 'fttak.token';

/** The stored bearer token (set at login), or null. */
export function getToken() {
  return localStorage.getItem(TOKEN_KEY);
}

export function setToken(token) {
  if (token) localStorage.setItem(TOKEN_KEY, token);
  else localStorage.removeItem(TOKEN_KEY);
}

function authHeader() {
  const token = getToken();
  // Send both schemes: FT-TAK-native routes read the Bearer header, while the
  // OTS-compatible routes (Flask-Security semantics) read Authentication-Token
  // (or an auth_token query param, which we don't use).
  return token ? { authorization: `Bearer ${token}`, 'authentication-token': token } : {};
}

/** Fetch JSON from the API; returns null on any failure. */
async function getJson(path) {
  try {
    const res = await fetch(`${BASE}${path}`, {
      headers: { accept: 'application/json', ...authHeader() },
    });
    if (!res.ok) return null;
    return await res.json();
  } catch {
    return null;
  }
}

/** Send JSON; resolves to { ok, status, body } — mutations need the 400 body. */
async function sendJson(method, path, body) {
  try {
    const res = await fetch(`${BASE}${path}`, {
      method,
      headers: { 'content-type': 'application/json', accept: 'application/json', ...authHeader() },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    let parsed = null;
    try {
      parsed = await res.json();
    } catch {
      /* empty body is fine */
    }
    return { ok: res.ok, status: res.status, body: parsed };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

// ---- system ---------------------------------------------------------------

/** Server health: { status, tcpPort, provider }. */
export function getHealth() {
  return getJson('/health');
}

/**
 * Authenticated principal. The backend speaks the OTS /api/me contract: 200 →
 * the bare OTS user object (no envelope), 401 → getJson yields null. A small
 * adapter keeps the rest of the app on a stable shape:
 *   { authenticated, username, role, raw } — role is 'administrator' when any
 * role carries that name, else the first role name (or null).
 */
export async function getMe() {
  const body = await getJson('/me');
  if (!body?.username) return { authenticated: false };
  const names = (body.roles ?? [])
    .map((r) => (typeof r === 'string' ? r : r?.name))
    .filter(Boolean);
  return {
    authenticated: true,
    username: body.username,
    role: names.includes('administrator') ? 'administrator' : names[0] ?? null,
    raw: body,
  };
}

/** Log in; on success stores the bearer token. Returns { ok, status, body }. */
export async function login(username, password) {
  const res = await sendJson('POST', '/auth/login', { username, password });
  if (res.ok && res.body?.token) setToken(res.body.token);
  return res;
}

/** Log out: revoke the token server-side and clear it locally. */
export async function logout() {
  await sendJson('POST', '/auth/logout');
  setToken(null);
}

/** Dashboard counters: { eudsOnline, cotStored, missions, federations, dataPackages, groups, plugins }. */
export function getStats() {
  return getJson('/stats');
}

/** Live process/runtime telemetry: { uptimeSeconds, startedAt, cpuPercent, processorCount, memory, threads, gc, runtime, os }. */
export function getSystemStats() {
  return getJson('/stats/system');
}

/** Fleet breakdown: { byPlatform:[{platform,count}], byVersion:[{platform,version,count}], devices:[…] }. */
export function getDeviceStats() {
  return getJson('/stats/devices');
}

// ---- live map: presence + CoT --------------------------------------------

/**
 * End User Devices with last-known presence. Default: seen in the last 5
 * minutes (online). With includeStale, everything seen in the last 24h —
 * the 5min-24h band renders as "standby" (device connected, ATAK backgrounded).
 */
export function getEuds(includeStale = false) {
  return getJson(includeStale ? '/euds?includeStale=true' : '/euds');
}

/**
 * EUDs via the OTS-compatible contract (paginated; unwrapped to the results
 * array of snake_case rows): { uid, callsign, device, os, platform, version,
 * phone_number, last_event_time (HTTP-date), last_status ("Connected" |
 * "Disconnected"), username (owner, null when unowned), user_id, last_point,
 * team, team_color, team_role, data_packages, config_hash }. This is the
 * ownership-aware roster; per_page=200 sidesteps the OTS default-10 page cap.
 */
export async function getOtsEuds() {
  const body = await getJson('/eud?per_page=200');
  if (!body) return null;
  return Array.isArray(body) ? body : body.results ?? [];
}

/** The most recent CoT events (compact CotFrame projection), newest first. */
export function getRecentCot(limit = 200) {
  return getJson(`/cot/recent?limit=${limit}`);
}

/** Inject a raw CoT XML document through the HTTP ingestion path (testing). */
export function injectCot(xml) {
  return sendJson('POST', '/cot', xml);
}

// ---- chat (GeoChat) -------------------------------------------------------

/** Chat history: [{ uid, senderUid, senderCallsign, room, text, sentAt }], newest last. */
// ---- events + audit + geofences -------------------------------------------

/** COT EVENTS feed (geofence crossings, deletes, mission lifecycle, alerts), newest first.
 * Optional q: case-insensitive search over the whole retained log. */
export function getEvents(limit = 200, q) {
  return getJson(`/events?limit=${limit}${q ? `&q=${encodeURIComponent(q)}` : ''}`);
}

/** AUDIT feed (admin/system actions), newest first. Optional q as getEvents. */
export function getAudit(limit = 200, q) {
  return getJson(`/audit?limit=${limit}${q ? `&q=${encodeURIComponent(q)}` : ''}`);
}

/** Configured geofences. */
export function getGeofences() {
  return getJson('/geofences');
}

export function createGeofence(body) {
  return sendJson('POST', '/geofences', body);
}

export function updateGeofence(id, patch) {
  return sendJson('PUT', `/geofences/${encodeURIComponent(id)}`, patch);
}

export function deleteGeofence(id) {
  return sendJson('DELETE', `/geofences/${encodeURIComponent(id)}`);
}

/** Re-send the fence shapes to every TAK client now ("Send to ATAK"). */
export function broadcastGeofence(id) {
  return sendJson('POST', `/geofences/${encodeURIComponent(id)}/broadcast`);
}

/** Fence ids the current user opted into web zone alerts for (default: none). */
export function getZoneNotifies() {
  return getJson('/geofences/notify');
}

/** Toggle the current user's zone-alert opt-in for one fence. */
export function setZoneNotify(id, on) {
  return sendJson(on ? 'PUT' : 'DELETE', `/geofences/${encodeURIComponent(id)}/notify`);
}

// ---- image overlays (imported KMZ GroundOverlays) --------------------------

/** Imported image overlays: [{ id, name, north, south, east, west, rotationDeg, opacityPct, enabled, origin }].
 *  origin = the package/KMZ the overlay was imported out of (null when unknown). */
export function getImageOverlays() {
  return getJson('/overlays');
}

/** Patch an image overlay: { name?, opacityPct?, enabled? } — shared server-side. */
export function updateImageOverlay(id, patch) {
  return sendJson('PUT', `/overlays/${encodeURIComponent(id)}`, patch);
}

export function deleteImageOverlay(id) {
  return sendJson('DELETE', `/overlays/${encodeURIComponent(id)}`);
}

/** The overlay's image URL (maplibre fetches it with the bearer header). */
export function imageOverlayUrl(id) {
  return `${window.location.origin}${BASE}/overlays/${encodeURIComponent(id)}/image`;
}

/** XYZ raster-tile template for the overlay, warped server-side so MapLibre
 *  drapes it on the DEM in 3D/3D+ (bearer added via transformRequest). */
export function imageOverlayTilesUrl(id) {
  return `${window.location.origin}${BASE}/overlays/${encodeURIComponent(id)}/tiles/{z}/{x}/{y}.png`;
}

export function getChat(limit = 200) {
  return getJson(`/chat?limit=${limit}`);
}

/** Send a chat message to the net; sender is the logged-in user. Returns { uid }. */
export function sendChat(text, to = null, toUid = null) {
  return sendJson('POST', '/chat', { text, to, toUid });
}

// ---- markers (operator-placed CoT) ----------------------------------------

/** Drop a marker on the board; type is a CoT atom (e.g. "a-u-G"). Returns { uid }. */
export function createMarker({ lat, lon, type, name }) {
  return sendJson('POST', '/markers', { lat, lon, type, name });
}

/**
 * Edit a marker: re-issues the object with the same uid and merged fields
 * (newest-wins everywhere). type, when sent, must be a base ground atom
 * (a-u-G / a-f-G / a-n-G / a-h-G); omit fields to leave them unchanged.
 */
export function updateMarker(uid, { name, type, lat, lon } = {}) {
  return sendJson('PUT', `/markers/${encodeURIComponent(uid)}`, { name, type, lat, lon });
}

/**
 * Draw a shared shape on the board — every TAK client receives it as a normal
 * ATAK drawing object. kind: polygon|line ({points:[{lat,lon}]}) or circle
 * ({lat, lon, radiusMeters}); colors are #RRGGBB. Returns { uid }.
 */
export function createShape(body) {
  return sendJson('POST', '/shapes', body);
}

/** Remove a marker/shape from the board (and the net). */
export function deleteMarker(uid) {
  return sendJson('DELETE', `/markers/${encodeURIComponent(uid)}`);
}

/**
 * Re-broadcast a stored CoT object (marker, shape, chat) with fresh
 * timestamps. callsign null = all TAK clients; set = only that contact
 * (server-side Marti dest routing). Returns { uid, sentTo }.
 */
export function sendCot(uid, callsign = null) {
  return sendJson('POST', `/cot/${encodeURIComponent(uid)}/send`, { callsign });
}

// ---- casevac (9-line MEDEVAC) ---------------------------------------------

/** [{ uid, senderUid, callsign, lat, lon, timestamp, title, medevac, zmist, receivedAt }] newest first. */
export function getCasevacs() {
  return getJson('/casevac');
}

export function getCasevac(uid) {
  return getJson(`/casevac/${encodeURIComponent(uid)}`);
}

/** Raise a CasEvac. fields is the 9-line key/value map (string values). Returns { uid }. */
export function createCasevac({ title, lat, lon, senderUid, fields }) {
  return sendJson('POST', '/casevac', { title, lat, lon, senderUid, fields });
}

export function deleteCasevac(uid) {
  return sendJson('DELETE', `/casevac/${encodeURIComponent(uid)}`);
}

// ---- alerts (emergency beacons) -------------------------------------------

/** [{ uid, type, callsign, lat, lon, active, time, receivedAt }] active first. */
export function getAlerts(activeOnly = false) {
  return getJson(activeOnly ? '/alerts?activeOnly=true' : '/alerts');
}

/** Clear an active alert. */
export function cancelAlert(uid) {
  return sendJson('POST', `/alerts/${encodeURIComponent(uid)}/cancel`);
}

// ---- missions -------------------------------------------------------------

export function getMissions() {
  return getJson('/missions');
}

/** [{ id, name, description, tool, creatorUid, createTime, itemCount, subscribers: [clientUid] }]. */
export function getMissionsOverview() {
  return getJson('/missions/overview');
}

/** A mission's items as CoT frames (same DTO as /api/cot/recent). */
export function getMissionItems(name) {
  return getJson(`/missions/${encodeURIComponent(name)}/items`);
}

/**
 * ATAK-style mission detail: { name, description, mapItems:[CoT frames],
 * missing:[{uid,addedAt,creatorUid,restorable}] (attached items whose uid no
 * longer resolves — deleted from the map), photos:[{hash,name,size,mime,
 * submittedAt}], files:[…], log:[{type, actor, action, target, timestamp}]
 * (newest first), counts:{mapItems,missing,photos,files} }.
 */
export function getMissionDetail(name) {
  return getJson(`/missions/${encodeURIComponent(name)}/detail`);
}

/** Add stored objects to a mission by uid. Returns { added }. */
export function addMissionItems(name, uids) {
  return sendJson('POST', `/missions/${encodeURIComponent(name)}/items`, { uids });
}

/** Remove one object from a mission. Returns { removed }. */
export function removeMissionItem(name, uid) {
  return sendJson(
    'DELETE',
    `/missions/${encodeURIComponent(name)}/items/${encodeURIComponent(uid)}`
  );
}

/** Remove a hash-addressed content item (photo/file) from a mission. The shared
 * blob stays on disk (other missions/packages may reference it). { removed }. */
export function removeMissionContent(name, hash) {
  return sendJson(
    'DELETE',
    `/missions/${encodeURIComponent(name)}/contents/${encodeURIComponent(hash)}`
  );
}

/**
 * Re-populate the map from a mission: re-ingest each item's CoT (live copy or
 * attach-time snapshot) with fresh timestamps. uids narrow the restore; empty
 * = all items. Returns { restored, unrestorable: [uid] }.
 */
export function restoreMissionItems(name, uids = []) {
  return sendJson('POST', `/missions/${encodeURIComponent(name)}/restore`, { uids });
}

export function deleteMission(id) {
  return sendJson('DELETE', `/missions/${encodeURIComponent(id)}`);
}

/** Updates a mission's description and/or tool. Name is immutable. */
export function updateMission(id, patch) {
  return sendJson('PUT', `/missions/${encodeURIComponent(id)}`, patch);
}

export function getMission(id) {
  return getJson(`/missions/${encodeURIComponent(id)}`);
}

/** Create a mission; 400 returns { error }. tool is "public" | "vbm". */
export function createMission({ name, description, tool }) {
  return sendJson('POST', '/missions', { name, description, tool });
}

// ---- scheduled jobs -------------------------------------------------------

/** Maintenance jobs: [{ id, name, kind, description, enabled, intervalMinutes,
 *  paramDays, lastRunAt, lastResult, lastDurationMs, nextRunAt, runnable }]. */
export function getJobs() {
  return getJson('/jobs');
}

/** Reschedule/toggle a job; patch is { enabled?, intervalMinutes?, paramDays? }. */
export function updateJob(id, patch) {
  return sendJson('PUT', `/jobs/${encodeURIComponent(id)}`, patch);
}

/** Runs the job immediately; resolves { result, durationMs }. */
export function runJob(id) {
  return sendJson('POST', `/jobs/${encodeURIComponent(id)}/run`, {});
}

// ---- shared notes ---------------------------------------------------------

/** Shared operator notes, oldest first: [{ id, text, author, createdAt, updatedAt }]. */
export function getNotes() {
  return getJson('/notes');
}

export function createNote(text) {
  return sendJson('POST', '/notes', { text });
}

/** Edit a note's text — allowed for the author or an administrator. */
export function updateNote(id, text) {
  return sendJson('PUT', `/notes/${encodeURIComponent(id)}`, { text });
}

export function deleteNote(id) {
  return sendJson('DELETE', `/notes/${encodeURIComponent(id)}`);
}

// ---- federations ----------------------------------------------------------

export function getFederations() {
  return getJson('/federations');
}

/** Create a federation link; protocol is "v1" | "v2". */
export function createFederation({ name, host, port, protocol, enabled }) {
  return sendJson('POST', '/federations', { name, host, port, protocol, enabled });
}

/** Update a federation link; omitted fields keep their value. */
export function updateFederation(id, patch) {
  return sendJson('PUT', `/federations/${encodeURIComponent(id)}`, patch);
}

export function deleteFederation(id) {
  return sendJson('DELETE', `/federations/${encodeURIComponent(id)}`);
}

// ---- data packages --------------------------------------------------------

export function getDataPackages() {
  return getJson('/datapackages');
}

/** Register a data package; group is the RBAC scope. */
export function createDataPackage({ name, hash, sizeBytes, mimeType, group }) {
  return sendJson('POST', '/datapackages', { name, hash, sizeBytes, mimeType, group });
}

/** Rename a data package / change its RBAC group ("" clears the group). */
export function updateDataPackage(id, patch) {
  return sendJson('PUT', `/datapackages/${encodeURIComponent(id)}`, patch);
}

/** Delete a data package record (its blob too when no other record shares it). */
export function deleteDataPackage(id) {
  return sendJson('DELETE', `/datapackages/${encodeURIComponent(id)}`);
}

/** Upload a real file as a data package; hash/size/mime are computed server-side.
 *  `groups` is an array of team names the package is visible to (empty = public). */
export async function uploadDataPackage(file, groups = []) {
  const fd = new FormData();
  fd.append('file', file);
  for (const g of groups) if (g) fd.append('groups', g);
  try {
    const res = await fetch(`${BASE}/datapackages/upload`, {
      method: 'POST',
      headers: { ...authHeader() }, // let the browser set the multipart boundary
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

/**
 * Authenticated binary GET → Blob (for previews/object URLs). Returns the
 * Blob, or null on any failure. Callers own URL.createObjectURL/revoke.
 */
export async function fetchBlob(path) {
  try {
    const res = await fetch(`${BASE}${path}`, { headers: { ...authHeader() } });
    if (!res.ok) return null;
    return await res.blob();
  } catch {
    return null;
  }
}

/** Authenticated binary GET → browser download via an object-URL anchor. */
export async function downloadPath(path, filename) {
  const blob = await fetchBlob(path);
  if (!blob) return false;
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename || 'download';
  document.body.appendChild(a);
  a.click();
  a.remove();
  URL.revokeObjectURL(url);
  return true;
}

/** Fetch a stored data package (with auth) and trigger a browser download. */
export function downloadDataPackage(id, name) {
  return downloadPath(`/datapackages/${encodeURIComponent(id)}/download`, name || 'package');
}

/** Download hash-addressed content (mission files/photos, etc.). */
export function downloadContent(hash, name) {
  return downloadPath(`/content/${encodeURIComponent(hash)}/download`, name || hash);
}

/** Fetch hash-addressed content as a Blob (for inline image previews). */
export function fetchContentBlob(hash) {
  return fetchBlob(`/content/${encodeURIComponent(hash)}/download`);
}

/**
 * List a data package's zip entries. Status-aware (unlike getJson) so the
 * explorer can tell "empty zip" from "not a zip at all" / "blob missing":
 * resolves { ok, status, body } where body is { entries } or { error }.
 */
export async function getDataPackageContents(id) {
  try {
    const res = await fetch(`${BASE}/datapackages/${encodeURIComponent(id)}/contents`, {
      headers: { accept: 'application/json', ...authHeader() },
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

/** Geolocated items inside a package (CoT + KML features) for show-on-map. */
export function getDataPackageMapItems(id) {
  return getJson(`/datapackages/${encodeURIComponent(id)}/mapitems`);
}

/** Download one entry out of a data package zip. */
export function downloadDataPackageEntry(id, path) {
  const name = String(path).split('/').pop() || 'entry';
  return downloadPath(
    `/datapackages/${encodeURIComponent(id)}/entry?path=${encodeURIComponent(path)}`,
    name
  );
}

/**
 * Build a data package from uploaded files (and/or existing content hashes
 * and/or map-source ids whose ATAK XML gets bundled in). Multipart: name,
 * repeated "file", "hashes", "mapSourceIds". Returns { ok, status, body }.
 */
export async function buildDataPackage({ name, files, hashes, mapSourceIds }) {
  const fd = new FormData();
  fd.append('name', name);
  for (const f of files ?? []) fd.append('file', f);
  for (const h of hashes ?? []) fd.append('hashes', h);
  for (const id of mapSourceIds ?? []) fd.append('mapSourceIds', id);
  try {
    const res = await fetch(`${BASE}/datapackages/build`, {
      method: 'POST',
      headers: { ...authHeader() },
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

// ---- map sources (ATAK-compatible tile sources) ---------------------------

/** [{ id, name, url, webUrl, minZoom, maxZoom, tileType, backgroundColor, builtIn, createdAt }]. */
export function getMapSources() {
  return getJson('/mapsources');
}

/** Create a tile source from a web {z}/{x}/{y} URL template. */
export function createMapSource(body) {
  return sendJson('POST', '/mapsources', body);
}

/** Upload an ATAK <customMapSource> XML document (multipart file). */
/** Upload one or more ATAK map-source XML files (each may hold several). */
/** Inspect uploaded file(s) — KMZ/KML/zip/CoT/map-source, or a whole folder —
 * into routable items. Folder picks keep their relative paths as filenames. */
export async function inspectImport(files) {
  const fd = new FormData();
  for (const f of Array.isArray(files) ? files : [files]) {
    fd.append('file', f, f.webkitRelativePath || f.name);
  }
  try {
    const res = await fetch(`${BASE}/import/inspect`, { method: 'POST', headers: { ...authHeader() }, body: fd });
    let body = null;
    try { body = await res.json(); } catch { /* none */ }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

/** Apply a routing plan: { importId, items:[{ id, action }] } — action = board | mission:<name> | mapsource | ignore. */
export function applyImport(importId, items) {
  return sendJson('POST', '/import/apply', { importId, items });
}

export async function uploadMapSource(files) {
  const fd = new FormData();
  for (const f of Array.isArray(files) ? files : [files]) fd.append('file', f);
  try {
    const res = await fetch(`${BASE}/mapsources/upload`, {
      method: 'POST',
      headers: { ...authHeader() },
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

/** Download all custom (non-built-in) sources as one ATAK-importable XML. */
export function exportMapSources() {
  return downloadPath('/mapsources/export', 'fttak-mapsources.xml');
}

/** Download a source's ATAK customMapSource XML. */
export function downloadMapSourceXml(id, name) {
  return downloadPath(`/mapsources/${encodeURIComponent(id)}/xml`, `${name || 'mapsource'}.xml`);
}

export function deleteMapSource(id) {
  return sendJson('DELETE', `/mapsources/${encodeURIComponent(id)}`);
}

/** Patch a map source's enrollment flag: { installOnEnrollment }. */
export function updateMapSource(id, patch) {
  return sendJson('PUT', `/mapsources/${encodeURIComponent(id)}`, patch);
}

// ---- offline maps (area downloads for disconnected ops) -------------------

/** { maxTiles, sources: [{id,label,maxZoom}], jobs: [{id,name,status,tilesDone,…}] }. */
export function getOfflineMaps() {
  return getJson('/offlinemaps');
}

/** Composer: one bbox + a set of layers. Body:
 *  { name, minLat, minLon, maxLat, maxLon, tiles?: {source,minZoom,maxZoom},
 *    dtedLevel?, buildingsPackage?, overlayIds?: [], groups?: [], delivery, mission? }. */
export function composeOfflinePackage(body) {
  return sendJson('POST', '/offlinemaps/compose', body);
}

/** Estimate a composer build → { tiles, approxMb, dtedTiles, maxTiles, maxDted }. */
export function estimateOfflinePackage(body) {
  return sendJson('POST', '/offlinemaps/compose/estimate', body);
}

export function cancelOfflineMap(id) {
  return sendJson('POST', `/offlinemaps/${encodeURIComponent(id)}/cancel`);
}

export function deleteOfflineMap(id) {
  return sendJson('DELETE', `/offlinemaps/${encodeURIComponent(id)}`);
}

/** Wrap the finished MBTiles into a data package devices can sync. */
export function packageOfflineMap(id) {
  return sendJson('POST', `/offlinemaps/${encodeURIComponent(id)}/package`);
}

/** Attach a finished map's data package to a mission (name or id), publishing
 *  the package first if needed → { mission, job }. Subscribed EUDs pull it. */
export function attachOfflineMapToMission(id, mission) {
  return sendJson('POST', `/offlinemaps/${encodeURIComponent(id)}/mission`, { mission });
}

/** Download the finished MBTiles (authenticated). */
export function downloadOfflineMap(id, name) {
  return downloadPath(`/offlinemaps/${encodeURIComponent(id)}/file`, `${name || 'offline-map'}.mbtiles`);
}

/** Upload an existing .mbtiles as an offline map (multipart). */
export async function uploadOfflineMap(file, name) {
  const fd = new FormData();
  fd.append('file', file);
  if (name) fd.append('name', name);
  try {
    const res = await fetch(`${BASE}/offlinemaps/upload`, {
      method: 'POST',
      headers: { ...authHeader() },
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

/** Offline maps servable as web layers (any signed-in user): [{ id, name, minZoom, maxZoom, bounds, format }]. */
export function getOfflineMapLayers() {
  return getJson('/offlinemaps/layers');
}

// ---- network (port firewall, Admin → Network) -----------------------------

/** { globalAllowList, ports: [{ key, label, port, boundAtBoot, enabled, allowList }] }. */
export function getNetwork() {
  return getJson('/network');
}

/** Body: { globalAllowList?, cotTcp?: {enabled, allowList}, cotTls?, marti?, enrollment? }. */
export function updateNetwork(body) {
  return sendJson('PUT', '/network', body);
}

/** Public (Let's Encrypt) certificate for the enrollment endpoint: status. */
export function getPublicCert() {
  return getJson('/network/publiccert');
}

/** Upload certbot-style fullchain.pem + privkey.pem (restart required to serve). */
export async function uploadPublicCert(certFile, keyFile) {
  const fd = new FormData();
  fd.append('cert', certFile);
  fd.append('key', keyFile);
  try {
    const res = await fetch(`${BASE}/network/publiccert`, {
      method: 'POST',
      headers: { ...authHeader() },
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

export function clearPublicCert() {
  return sendJson('DELETE', '/network/publiccert');
}

/** Switch to auto-managed Let's Encrypt: { domain, email, termsAccepted, webAccess? }. */
export function configureAcme(body) {
  return sendJson('POST', '/network/publiccert/acme', body);
}

/** Ask the built-in ACME client to issue/renew right now. */
export function renewAcme() {
  return sendJson('POST', '/network/publiccert/acme/renew');
}

/** Toggle direct HTTPS web access; optional port persists WebHttpsPort. */
export function setCertWebAccess(enabled, port = null) {
  return sendJson('PUT', '/network/publiccert/webaccess', port ? { enabled, port } : { enabled });
}

/** First-run wizard: certificate mode + web access (public while unconfigured). */
export function setupPublicCert(body) {
  return sendJson('POST', '/setup/publiccert', body);
}

// ---- API keys (programmatic credentials, Admin → API Keys) ----------------

/** [{ id, name, prefix, username, createdAt, expiresAt, lastUsedAt, disabled }]. */
export function getApiKeys() {
  return getJson('/apikeys');
}

/** Create a key; the response body carries the plaintext `key` exactly once. */
export function createApiKey(body) {
  return sendJson('POST', '/apikeys', body);
}

/** Patch { name?, disabled? }. */
export function updateApiKey(id, body) {
  return sendJson('PATCH', `/apikeys/${encodeURIComponent(id)}`, body);
}

export function deleteApiKey(id) {
  return sendJson('DELETE', `/apikeys/${encodeURIComponent(id)}`);
}

// ---- CoT gateways (mesh/radio edge links, Admin → Gateways) ---------------

/** [{ id, name, type, enabled, health, lastHeartbeat, version, config, status }].
 * health: 'online' | 'degraded' | 'offline'. config is the remotely-managed,
 * type-specific settings the gateway daemon polls for. */
export function getGateways() {
  return getJson('/gateways');
}

/** Create a gateway; the response body carries { gateway, apiKey (plaintext,
 * once), installCommand } — the one-shot `curl … | sudo sh` install line. */
export function createGateway(body) {
  return sendJson('POST', '/gateways', body);
}

/** Patch { name?, enabled?, config? } — config is the remote-managed settings. */
export function updateGateway(id, body) {
  return sendJson('PUT', `/gateways/${encodeURIComponent(id)}`, body);
}

export function deleteGateway(id) {
  return sendJson('DELETE', `/gateways/${encodeURIComponent(id)}`);
}

/** Tail of a gateway's streamed daemon log → { exists, log, bytes, truncated }. */
export function getGatewayLog(id) {
  return getJson(`/gateways/${encodeURIComponent(id)}/logs`);
}

/** { latest, autoUpdate, releases: [{ tag, name, publishedAt, prerelease }] }
 * — available ft-cot-gateway releases for the self-update version picker. */
export function getGatewayReleases() {
  return getJson('/gateways/releases');
}

/** Bypass the 10-minute release cache and refetch from GitHub right now; same
 * response shape as getGatewayReleases(). */
export function scanGatewayReleases() {
  return sendJson('POST', '/gateways/releases/scan');
}

/** Fleet-wide health rollup for the "helicopter view": { generatedAt, totals:
 * {gateways, online, degraded, offline, unknown, towers, towersOnline,
 * nodesHeard, pending, acked, failed, deliverySuccessPct, inbound24h,
 * outbound24h, echoes24h}, gateways: [per-gateway row with the same fields] }. */
export function getGatewayFleetHealth() {
  return getJson('/gateways/fleet-health');
}

/** Set fleet-wide settings: { autoUpdate: bool, defaults?: {chatEnabled, meshTxChannel,
 * cotRoom, callsignPrefix, groupName, groupRole, staleSeconds, heartbeatSeconds,
 * configPollSeconds} } — defaults are inherited by any gateway leaving that field null. */
export function setGatewaySettings(body) {
  return sendJson('PUT', '/gateways/settings', body);
}

/** Pin a target version on all gateways (or the given ids): { version?, ids? }.
 * version defaults to 'latest'. Daemons self-update on their next poll. */
export function upgradeGateways(body) {
  return sendJson('POST', '/gateways/upgrade', body);
}

/** Re-reveal the one-shot install command + API key for an existing gateway
 * (same id/key/config): { name, apiKey, installCommand }. */
export function reinstallGateway(id) {
  return sendJson('POST', `/gateways/${encodeURIComponent(id)}/reinstall`);
}

/** One-shot: ask the gateway to reconnect and re-run its handshake on its
 * next config poll, re-capturing channels/PSKs and the raw radio config. */
export function refreshGateway(id) {
  return sendJson('POST', `/gateways/${encodeURIComponent(id)}/refresh`);
}

/** Debug: this gateway's outbound chat queue (pending + recently delivered),
 * newest first — did a given GeoChat message actually reach the daemon? */
export function getGatewayChatQueue(id, limit) {
  const q = limit ? `?limit=${encodeURIComponent(limit)}` : '';
  return getJson(`/gateways/${encodeURIComponent(id)}/chat-queue${q}`);
}

/** Kill one stuck/unwanted queued chat message. */
export function killGatewayChatQueueItem(id, itemId) {
  return sendJson('DELETE', `/gateways/${encodeURIComponent(id)}/chat-queue/${encodeURIComponent(itemId)}`);
}

/** Clear this gateway's entire pending chat backlog (delivered history untouched). */
export function clearGatewayChatQueueBacklog(id) {
  return sendJson('DELETE', `/gateways/${encodeURIComponent(id)}/chat-queue`);
}

/** The universal message audit for a gateway: every mesh chat in/out, bridged
 * or dropped, with outcome + delivery proof. direction = 'inbound'|'outbound'|undefined. */
export function getGatewayMessages(id, { direction, limit } = {}) {
  const q = new URLSearchParams();
  if (direction) q.set('direction', direction);
  if (limit) q.set('limit', limit);
  const s = q.toString();
  return getJson(`/gateways/${encodeURIComponent(id)}/messages${s ? `?${s}` : ''}`);
}

/** One-shot: restart just the daemon process on its next config poll (systemd
 * relaunches it immediately — no elevated privilege needed). */
export function restartGatewayService(id) {
  return sendJson('POST', `/gateways/${encodeURIComponent(id)}/restart-service`);
}

/** One-shot: reboot the whole host on its next config poll. Only takes effect
 * on gateways reinstalled after the privileged reboot-watcher unit shipped. */
export function restartGatewayHost(id) {
  return sendJson('POST', `/gateways/${encodeURIComponent(id)}/restart-host`);
}

// ---- device profiles (preferences pushed to TAK devices) ------------------

/** [{ id, preferenceKey, preferenceValue, valueClass, enrollment, connection, active, eudUid, publishTime }]. */
export function getProfiles() {
  return getJson('/profiles');
}

/** Create a profile preference entry; valueClass defaults server-side to String. */
export function createProfile(body) {
  return sendJson('POST', '/profiles', body);
}

/** Update a profile entry (partial body ok). */
export function updateProfile(id, body) {
  return sendJson('PUT', `/profiles/${encodeURIComponent(id)}`, body);
}

export function deleteProfile(id) {
  return sendJson('DELETE', `/profiles/${encodeURIComponent(id)}`);
}

/**
 * Preview exactly which preference entries a user/device would receive, with
 * the same group/priority/device selection the Marti endpoints run. Returns
 * { username, clientUid, groups, enrollment:[{key,value,scope,priority,wins}],
 *   connection:[…] }.
 */
export function previewProfiles({ username, clientUid } = {}) {
  const q = new URLSearchParams();
  if (username) q.set('username', username);
  if (clientUid) q.set('clientUid', clientUid);
  return getJson(`/profiles/preview?${q.toString()}`);
}

/** Export all profiles: { exportedAt, profiles:[…] }. */
export function exportProfiles() {
  return getJson('/profiles/export');
}

/** Import profiles from a JSON backup or an ATAK preference.pref XML. */
export function importProfiles({ profiles, pref, replace } = {}) {
  return sendJson('POST', '/profiles/import', { profiles, pref, replace });
}

// ---- update-server packages (APKs served to ATAK's app manager) -----------

export function getPackages() {
  return getJson('/packages');
}

/**
 * Upload an APK to the update server. `apk` is the required file, `icon` an
 * optional image; remaining fields append as form values (booleans become
 * "true"/"false"). Returns { ok, status, body } with { id, apkHash } on 200.
 */
export async function uploadPackage({ apk, icon, ...fields }) {
  const fd = new FormData();
  fd.append('apk', apk);
  if (icon) fd.append('icon', icon);
  for (const [k, v] of Object.entries(fields)) {
    if (v !== undefined && v !== null && v !== '') fd.append(k, String(v));
  }
  try {
    const res = await fetch(`${BASE}/packages/upload`, {
      method: 'POST',
      headers: { ...authHeader() }, // browser sets the multipart boundary
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

export function deletePackage(id) {
  return sendJson('DELETE', `/packages/manage/${encodeURIComponent(id)}`);
}

// ---- access control (RBAC): groups + roles -------------------------------

/**
 * RBAC groups. The backend speaks the OTS paginated contract
 * ({ results, total_pages, current_page, per_page, total }); this unwraps to
 * the results array of { id, name, description, type, bitpos, created, … }.
 */
export async function getGroups() {
  const body = await getJson('/groups');
  if (!body) return null;
  return Array.isArray(body) ? body : body.results ?? [];
}

/** Create a group/channel; type is the group kind (free text). */
export function createGroup({ name, description, type }) {
  return sendJson('POST', '/groups', { name, description, type });
}

export function getRoles() {
  return getJson('/roles');
}

export function createRole({ name, description }) {
  return sendJson('POST', '/roles', { name, description });
}

/** Update a role's description (the name doubles as its id and is immutable). */
export function updateRole(id, description) {
  return sendJson('PUT', `/roles/${encodeURIComponent(id)}`, { description });
}

/** Delete a role; built-ins and roles still assigned to users are refused. */
export function deleteRole(id) {
  return sendJson('DELETE', `/roles/${encodeURIComponent(id)}`);
}

// ---- channels (CoT pub/sub scopes) + per-user subscriptions ---------------

/** [{ id, name, description, type }] — scoped to the CALLER's subscriptions
 * (admins included); feeds the operator map's channel filter. */
export function getChannels() {
  return getJson('/channels');
}

/** The FULL channel catalogue (admin only) — for management UIs that assign
 * channels, not for feed/filter surfaces. */
export function getAllChannels() {
  return getJson('/channels/all');
}

export function createChannel({ name, description }) {
  return sendJson('POST', '/channels', { name, description });
}

export function deleteChannel(name) {
  return sendJson('DELETE', `/channels/${encodeURIComponent(name)}`);
}

/** The CALLER's effective channels (direct grants ∪ group grants), any
 * signed-in user: { anonFallback, channels: [{ channel, canIn, canOut,
 * mutedIn, mutedOut, source: 'direct'|'group' }] }. Tuned-in = canIn &&
 * !mutedIn; mutedIn/mutedOut are the WEB view's own per-device tuning. */
export function getMyChannels() {
  return getJson('/channels/mine');
}

/** Tune the caller in/out of one of their channels per direction:
 * { in: bool?, out: bool? } — in=false mutes receiving, out=false mutes
 * sending. Writes the "web" pseudo-device's mute overlay (shared by all of
 * this user's browser sessions); the user's EUDs tune independently via
 * ATAK's channel selector and are never affected. */
export function setMyChannel(channel, dirs) {
  return sendJson('PUT', `/channels/mine/${encodeURIComponent(channel)}`, dirs);
}

/** Full matrix: { subscriptions: [{ username, channel, canIn, canOut }],
 * deviceMutes: [{ username, deviceUid, channel, mutedIn, mutedOut }] }. */
export function getChannelSubscriptions() {
  return getJson('/channels/subscriptions');
}

/** Dispatch: force ONE DEVICE's tuning on a channel its owner holds — same
 * { in, out } shape as setMyChannel, plus the owning username (devices carry
 * no identity of their own). Admin only; the device can still re-select the
 * channel itself afterward. */
export function setDeviceChannel(deviceUid, channel, { username, in: tuneIn, out: tuneOut }) {
  return sendJson(
    'PUT',
    `/devices/${encodeURIComponent(deviceUid)}/channels/${encodeURIComponent(channel)}`,
    { username, in: tuneIn, out: tuneOut }
  );
}

/** One user's subscriptions: [{ channel, canIn, canOut }]. */
export function getUserChannels(username) {
  return getJson(`/users/${encodeURIComponent(username)}/channels`);
}

/** Set a user's subscription to a channel. Both false removes it server-side. */
export function setUserChannel(username, channel, { canIn, canOut }) {
  return sendJson(
    'PUT',
    `/users/${encodeURIComponent(username)}/channels/${encodeURIComponent(channel)}`,
    { canIn, canOut }
  );
}

export function deleteUserChannel(username, channel) {
  return sendJson(
    'DELETE',
    `/users/${encodeURIComponent(username)}/channels/${encodeURIComponent(channel)}`
  );
}

// ---- groups (people): members + channel grants ----------------------------

/** [{ id, name, description, members:[username], channels:[{channel,canIn,canOut}] }]. */
export function getTeams() {
  return getJson('/teams');
}

export function createTeam({ name, description }) {
  return sendJson('POST', '/teams', { name, description });
}

export function deleteTeam(name) {
  return sendJson('DELETE', `/teams/${encodeURIComponent(name)}`);
}

export function addTeamMember(name, username) {
  return sendJson(
    'PUT',
    `/teams/${encodeURIComponent(name)}/members/${encodeURIComponent(username)}`
  );
}

export function removeTeamMember(name, username) {
  return sendJson(
    'DELETE',
    `/teams/${encodeURIComponent(name)}/members/${encodeURIComponent(username)}`
  );
}

/** Grant a whole group a channel. Both false removes it server-side. */
export function setTeamChannel(name, channel, { canIn, canOut }) {
  return sendJson(
    'PUT',
    `/teams/${encodeURIComponent(name)}/channels/${encodeURIComponent(channel)}`,
    { canIn, canOut }
  );
}

// ---- history / event replay -----------------------------------------------

/** Available window: { earliest, latest } (ISO strings) or null. */
export function getHistoryRange() {
  return getJson('/history/range');
}

/** Replay frames (oldest-first): [{ receivedAt, frame }]. */
export function getHistory({ from, to, uid, limit } = {}) {
  const qs = new URLSearchParams();
  if (from) qs.set('from', from);
  if (to) qs.set('to', to);
  if (uid) qs.set('uid', uid);
  if (limit) qs.set('limit', String(limit));
  const q = qs.toString();
  return getJson(`/history${q ? `?${q}` : ''}`);
}

// ---- video streams + recordings -------------------------------------------

/** [{ id, uid, alias, protocol, address, port, path, roverPort, rtspReliable, networkTimeout, bufferTime, active, lat, lon, url, createdAt }]. */
export function getVideos() {
  return getJson('/videos');
}

// ---- MediaMTX gateway manager ----------------------------------------------

/** Live streams on the gateway (admin). */
export function getMediaMtxPaths() {
  return getJson('/mediamtx/paths');
}

/** Manager settings { enabled, autoPublish, channel } (admin). */
export function getMediaMtxSettings() {
  return getJson('/mediamtx/settings');
}

export function saveMediaMtxSettings(body) {
  return sendJson('PUT', '/mediamtx/settings', body);
}

/** Recording state: { all, paths } — all-streams flag + per-path names. */
export function getRecordingState() {
  return getJson('/mediamtx/recording');
}

/** Start/stop recording one gateway path. */
export function setFeedRecord(path, on) {
  return sendJson('PUT', `/mediamtx/record/${encodeURIComponent(path)}`, { on });
}

// ---- Map Studio (built-in vector tile generation + serving) ----------------

/** Unified tile sources (proxy aliases + generated packages). */
export function getMapStudioSources() {
  return getJson('/mapstudio/sources');
}

/** Build-agent (mapbuilder sidecar) liveness: { online, lastContact, ageSeconds, building }. */
export function getMapStudioAgent() {
  return getJson('/mapstudio/agent');
}

/** Vector-tile build jobs. */
export function getMapBuilds() {
  return getJson('/mapstudio/jobs');
}

/** Queue a build: { name, area? (Geofabrik region), bounds? "minLon,minLat,maxLon,maxLat", minZoom?, maxZoom? }. */
export function createMapBuild(body) {
  return sendJson('POST', '/mapstudio/jobs', body);
}

export function cancelMapBuild(id) {
  return sendJson('DELETE', `/mapstudio/jobs/${encodeURIComponent(id)}`);
}

/** A build's full sidecar log (tail of the last 256 KB) → { exists, log, bytes, truncated }. */
export function getMapBuildLog(id) {
  return getJson(`/mapstudio/jobs/${encodeURIComponent(id)}/log`);
}

/** Generated vector packages. */
export function getMapPackages() {
  return getJson('/mapstudio/packages');
}

export function deleteMapPackage(name) {
  return sendJson('DELETE', `/mapstudio/packages/${encodeURIComponent(name)}`);
}

/** Publish a vector/3D-buildings package as a data package (vector tiles +
 *  StreamingTiles descriptor) → { package }. */
export function publishMapPackage(name) {
  return sendJson('POST', `/mapstudio/packages/${encodeURIComponent(name)}/package`);
}

/** Publish (if needed) + attach the package to a mission → { mission, package }. */
export function attachMapPackageToMission(name, mission) {
  return sendJson('POST', `/mapstudio/packages/${encodeURIComponent(name)}/mission`, { mission });
}

/** Set a package's ATAK base-layer mode: 'auto' | 'overlay' | 'base'
 *  → { name, overlayMode, overlay }. Stored in the MBTiles so it travels. */
export function setMapPackageOverlay(name, mode) {
  return sendJson('POST', `/mapstudio/packages/${encodeURIComponent(name)}/overlay`, { mode });
}

/** Tile-access token that locks Map Studio tiles/descriptor to our devices → { token, enabled }. */
export function getTileToken() {
  return getJson('/mapstudio/tiletoken');
}

/** Mint a new tile-access token (enables the lock) → { token, enabled }. */
export function regenerateTileToken() {
  return sendJson('POST', '/mapstudio/tiletoken/regenerate');
}

/** Clear the tile-access token (tiles open again) → { token:'', enabled:false }. */
export function clearTileToken() {
  return sendJson('DELETE', '/mapstudio/tiletoken');
}

/** Generated 3D buildings packages (3D Tiles + ATAK overlay). */
export function getMapPackages3d() {
  return getJson('/mapstudio/packages3d');
}

export function downloadMapPackage3d(name) {
  return downloadPath(`/mapstudio/packages3d/${encodeURIComponent(name)}/download`, `${name}-3dbuildings.zip`);
}

/** Publish a 3D buildings package as a shareable data package. */
export function publishMapPackage3d(name) {
  return sendJson('POST', `/mapstudio/packages3d/${encodeURIComponent(name)}/publish`);
}

/** Register a video stream; returns the created stream. */
export function createVideo(body) {
  return sendJson('POST', '/videos', body);
}

/**
 * Edit a stream in place (null/absent fields keep their value; clearPosition
 * takes it off the map). A positioned, active feed re-issues its CoT marker.
 */
export function updateVideo(id, body) {
  return sendJson('PUT', `/videos/${encodeURIComponent(id)}`, body);
}

export function deleteVideo(id) {
  return sendJson('DELETE', `/videos/${encodeURIComponent(id)}`);
}

/**
 * Share a feed over CoT: {} = every TAK client, { callsign } = one contact,
 * { channels: [...] } = those channels only. Returns { uid, sentTo }.
 */
export function sendVideo(id, body = {}) {
  return sendJson('POST', `/videos/${encodeURIComponent(id)}/send`, body);
}

/** Attach a feed to a mission (name or id). Returns { mission, uid, added }. */
export function addVideoToMission(id, mission) {
  return sendJson('POST', `/videos/${encodeURIComponent(id)}/mission`, { mission });
}

/** Package a feed as an ATAK video data package (videoConnections XML). { package }. */
export function addVideoToDataPackage(id) {
  return sendJson('POST', `/videos/${encodeURIComponent(id)}/package`);
}

/** [{ name, path, sizeBytes, recordedAt }]. */
export function getVideoRecordings() {
  return getJson('/videos/recordings');
}

/** Fetch a recording (range-enabled mp4) as a Blob for an inline <video>. */
export function fetchRecordingBlob(path) {
  const encoded = String(path).split('/').map(encodeURIComponent).join('/');
  return fetchBlob(`/videos/recordings/${encoded}`);
}

export function deleteVideoRecording(path) {
  const encoded = String(path).split('/').map(encodeURIComponent).join('/');
  return sendJson('DELETE', `/videos/recordings/${encoded}`);
}

/** Download a recording with auth (object-URL anchor). */
export function downloadVideoRecording(path, filename) {
  const encoded = String(path).split('/').map(encodeURIComponent).join('/');
  return downloadPath(`/videos/recordings/${encoded}`, filename || path.split('/').pop());
}

// ---- plugins --------------------------------------------------------------

export function getPlugins() {
  return getJson('/plugins');
}

/** Flip a plugin's enabled flag server-side (starts/stops it live). */
export function togglePlugin(id) {
  return sendJson('POST', `/plugins/${encodeURIComponent(id)}/toggle`);
}

/** Stop + start an enabled plugin in place (jobs/filters re-register). */
export function restartPlugin(id) {
  return sendJson('POST', `/plugins/${encodeURIComponent(id)}/restart`);
}

/** Remove a plugin (built-in: deactivated + hidden; uploaded: deleted). */
export function removePlugin(id) {
  return sendJson('DELETE', `/plugins/${encodeURIComponent(id)}`);
}

/** Re-add a previously removed built-in plugin. */
export function installPlugin(id) {
  return sendJson('POST', `/plugins/${encodeURIComponent(id)}/install`);
}

/** Upload a plugin .zip bundle (plugin.json manifest + assemblies). */
export async function uploadPlugin(file) {
  const fd = new FormData();
  fd.append('file', file);
  try {
    const res = await fetch(`${BASE}/plugins/upload`, {
      method: 'POST',
      headers: { ...authHeader() }, // let the browser set the multipart boundary
      body: fd,
    });
    let body = null;
    try {
      body = await res.json();
    } catch {
      /* no body */
    }
    return { ok: res.ok, status: res.status, body };
  } catch {
    return { ok: false, status: 0, body: null };
  }
}

/** Download an uploaded plugin's .zip bundle (built-ins have none). */
export function downloadPlugin(id, filename) {
  return downloadPath(`/plugins/${encodeURIComponent(id)}/download`, filename || `${id}.zip`);
}

/** A plugin's settings page data: { schema: [field…], values: {…} }. */
export function getPluginSettings(id) {
  return getJson(`/plugins/${encodeURIComponent(id)}/settings`);
}

export function savePluginSettings(id, values) {
  return sendJson('PUT', `/plugins/${encodeURIComponent(id)}/settings`, values);
}

/** Live plugin status: { running, lastError, status }. */
export function getPluginStatus(id) {
  return getJson(`/plugins/${encodeURIComponent(id)}/status`);
}

// ---- development / plugin SDK introspection --------------------------------

/**
 * Developer info for the admin Development page (admin-only):
 * { sdkVersion, capabilities[], pluginEndpoints[], pluginJobs[] }. null on failure.
 */
export function getDevInfo() {
  return getJson('/dev/info');
}

// ---- documentation (admin Docs page) ---------------------------------------

/** List the shipped docs (admin-only): { docs: [{ id, title, category }] }. */
export function getDocList() {
  return getJson('/manual');
}

/** Raw Markdown for one doc: { id, title, markdown }. null on failure. */
export function getDoc(id) {
  return getJson(`/manual/content?doc=${encodeURIComponent(id)}`);
}

// ---- meshtastic channels (OTS-compatible routes) ---------------------------

/**
 * Meshtastic channels (OTS paginated shape); unwrapped results array of
 * { psk, name, uplink_enabled, downlink_enabled, position_precision,
 *   lora_region, lora_hop_limit, lora_tx_enabled, lora_tx_power,
 *   lora_sx126x_rx_boosted_gain, modem_preset, url }. psk is null for
 * unencrypted channels. per_page=50 sidesteps the OTS default-10 page cap.
 */
export async function getMeshtasticChannels() {
  const body = await getJson('/meshtastic/channel?per_page=50');
  if (!body) return null;
  return Array.isArray(body) ? body : body.results ?? [];
}

/**
 * Add channel(s) from a meshtastic.org share URL. The backend splits a
 * multi-channel URL into one row per channel (each with its own canonical
 * URL), so callers should refetch the list rather than trust the response.
 * 400 → { success: false, error }.
 */
export function createMeshtasticChannel({ url, name }) {
  return sendJson('POST', '/meshtastic/channel', name ? { url, name } : { url });
}

/** Delete a channel by its stored canonical URL (percent-encoded — the #fragment must survive the query parser). */
export function deleteMeshtasticChannel(url) {
  return sendJson('DELETE', `/meshtastic/channel?url=${encodeURIComponent(url)}`);
}

/** Mint a random 32-byte PSK: { success, psk } — nothing is stored server-side. */
export function generateMeshtasticPsk() {
  return getJson('/meshtastic/generate_psk');
}

// ---- users ----------------------------------------------------------------

/**
 * Accounts. The backend speaks the OTS paginated contract; this unwraps to the
 * results array of OTS user objects — snake_case, keyed by username:
 * { id, username, email, active, roles:[{name,…}], last_login_at, … }.
 * (No displayName/createdAt/enabled — those were the old native shape.)
 */
export async function getUsers() {
  const body = await getJson('/users');
  if (!body) return null;
  return Array.isArray(body) ? body : body.results ?? [];
}

/** Create a user; role is "administrator" | "operator" | "viewer". */
export function createUser({ username, displayName, role, enabled, password }) {
  return sendJson('POST', '/users', { username, displayName, role, enabled, password });
}

// The OTS-compatible account mutations are keyed by username (the OTS list
// shape carries no FT-TAK-native user id). 400s return { success, error }.

/** Enable a disabled account. */
export function activateUser(username) {
  return sendJson('POST', '/user/activate', { username });
}

/** Disable an account (kills its sessions/tokens until re-activated). */
export function deactivateUser(username) {
  return sendJson('POST', '/user/deactivate', { username });
}

/** Admin reset of a user's password. */
export function resetUserPassword(username, newPassword) {
  return sendJson('POST', '/user/password/reset', { username, new_password: newPassword });
}

/** Delete an account (and its EUDs/certificates, per the OTS contract). */
export function deleteUserByName(username) {
  return sendJson('POST', '/user/delete', { username });
}

// ---- certificates (PKI) ---------------------------------------------------

/** { ca: { subject, notBefore, notAfter }, issued: IssuedCertificate[] }. */
export function getCerts() {
  return getJson('/certs');
}

/**
 * MDM-style policy/receipt overview for one device: cert, and what it's
 * assigned vs. what it's actually been sent (dataPackages, apks, profiles,
 * mapSources, channels), each row carrying { lastDelivered, status }.
 */
export function getDevicePolicy(uid) {
  return getJson(`/devices/${encodeURIComponent(uid)}/policy`);
}

/** Issue a client certificate from the CA; returns { ..., pem, pfxBase64 }. */
export function issueCert(commonName) {
  return sendJson('POST', '/certs', { commonName });
}

/** Revoke a certificate by serial: blocks reconnection + drops the live session. */
export function revokeCert(serial) {
  return sendJson('POST', `/certs/${encodeURIComponent(serial)}/revoke`);
}

/** Restore a previously revoked certificate. */
export function unrevokeCert(serial) {
  return sendJson('POST', `/certs/${encodeURIComponent(serial)}/unrevoke`);
}

/** Mass-revoke certs by serial in one call. One CRL rebuild for the whole batch;
 * returns { revoked, connectionsDropped }. */
export function revokeCerts(serials) {
  return sendJson('POST', '/certs/revoke', { serials });
}

/** Mass-restore (unrevoke) certs by serial. Returns { unrevoked }. */
export function unrevokeCerts(serials) {
  return sendJson('POST', '/certs/unrevoke', { serials });
}

/**
 * Delete a certificate record from the ledger: { deleted, serialNumber }.
 * The server refuses while the cert is still active — 409 { error: "…revoke
 * it before deleting" } — so callers should gate on revoked/expired.
 */
export function deleteCert(serial) {
  return sendJson('DELETE', `/certs/${encodeURIComponent(serial)}`);
}

/** Remove an EUD from the roster (revoke its cert too to block reconnection). */
export function deleteEud(uid) {
  return sendJson('DELETE', `/eud?uid=${encodeURIComponent(uid)}`);
}

/** Download the CA truststore (.p12) to import into a TAK client's truststore. */
export async function downloadTruststore() {
  try {
    const res = await fetch(`${BASE}/certs/truststore`, { headers: { ...authHeader() } });
    if (!res.ok) return false;
    const blob = await res.blob();
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = 'fttak-truststore.p12';
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
    return true;
  } catch {
    return false;
  }
}

/**
 * Download a ready-to-import ATAK/iTAK enrollment data package (.zip): CA
 * truststore + a connection profile pointing at this server's TLS port with
 * certificate enrollment. `host` defaults to the server's own hostname.
 */
export async function downloadEnrollmentPackage(client, name, host, cn) {
  try {
    const qs = new URLSearchParams();
    qs.set('client', client === 'itak' ? 'itak' : 'atak');
    if (name) qs.set('name', name);
    if (host) qs.set('host', host);
    if (cn) qs.set('cn', cn);
    const res = await fetch(`${BASE}/enrollment/package?${qs.toString()}`, {
      headers: { ...authHeader() },
    });
    if (!res.ok) return false;
    const blob = await res.blob();
    const cd = res.headers.get('content-disposition') || '';
    // Prefer RFC 5987 filename*=UTF-8''… (decode it); else plain filename= up to
    // the next ';'. The old regex grabbed everything after filename=, pulling the
    // filename*= part into the name.
    let filename = `${(name || 'FT-TAK').replace(/[^a-z0-9._-]+/gi, '_')}.zip`;
    const star = cd.match(/filename\*=(?:UTF-8'')?([^;]+)/i);
    const plain = cd.match(/filename=\s*"?([^";]+?)"?\s*(?:;|$)/i);
    if (star) {
      try { filename = decodeURIComponent(star[1].trim()); } catch { filename = star[1].trim(); }
    } else if (plain) {
      filename = plain[1].trim();
    }
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
    return true;
  } catch {
    return false;
  }
}

/**
 * Mint an ATAK enrollment QR for a user via the OTS-compatible
 * POST /api/atak_qr_string. Returns { ok, status, body } where body.qr_string
 * is a `tak://com.atakmap.app/enroll?host=…&username=…&token=<JWT>` deep link
 * the device scans to auto-enroll a client certificate. `max` caps the number
 * of enrollments the token allows (1 = genuinely one-time; the signClient
 * endpoint rejects it once total_uses reaches max); `exp` is an epoch-second
 * expiry. Admins may target any `username`; others only themselves.
 */
export async function generateAtakQr(username, { exp, max } = {}) {
  const body = {};
  if (username) body.username = username;
  if (exp !== undefined) body.exp = exp;
  if (max !== undefined) body.max = max;
  return sendJson('POST', '/atak_qr_string', body);
}

/**
 * Delete a user's enrollment token row (idempotent — 200 even with no row).
 * Needed before re-minting a spent one-time token: the POST upsert never
 * resets total_uses, so a fresh row (total_uses 0, new iat) is the only way to
 * re-issue a working max:1 QR. Admins may target any `username`.
 */
export async function deleteAtakQr(username) {
  const qs = username ? `?username=${encodeURIComponent(username)}` : '';
  return sendJson('DELETE', `/atak_qr_string${qs}`);
}

// ---- server settings ------------------------------------------------------

/** { baseHostname, tlsPort, tcpPort, enrollPort, secureApiPort, httpPort }. */
export function getSettings() {
  return getJson('/settings');
}

/** Update editable server settings (e.g. { baseHostname }). */
export function updateSettings(patch) {
  return sendJson('PUT', '/settings', patch);
}

/** Run a CoT-journal retention sweep immediately; returns { deleted }. */
export function runRetentionSweep() {
  return sendJson('POST', '/settings/retention/sweep');
}

// ---- first-run setup wizard ----------------------------------------------

/** { configured, userCount, adminCount, caReady }. */
export function getSetupStatus() {
  return getJson('/setup/status');
}

/** Create the first administrator (completes setup). */
export function createSetupAdmin({ username, displayName, password }) {
  return sendJson('POST', '/setup/admin', { username, displayName, password });
}

/** Configure + regenerate the certificate authority (setup wizard). */
export function createSetupCa(settings) {
  return sendJson('POST', '/setup/ca', settings);
}

// ---- system restart ---------------------------------------------------------

/** { pending } — true when a saved change needs a server restart. Admin-only. */
export function getRestartPending() {
  return getJson('/system/restart-pending');
}

/** Cleanly restart the server (docker brings it back). Admin-only. */
export function restartServer() {
  return sendJson('POST', '/system/restart');
}

// ---- service ports (Admin → Network) ---------------------------------------

/**
 * Configure service ports and per-listener cert sources (admin; restart applies).
 * Body (all optional): { httpPort, enrollPort, secureApiPort, tlsPort, tcpPort,
 * enrollmentCertSource, webCertSource } — sources are "selfsigned" | "public".
 */
export function setNetworkPorts(body) {
  return sendJson('PUT', '/network/ports', body);
}

// ---- server logs (Admin → Logs) ---------------------------------------------

/**
 * Live log tail (admin). params: { after?, limit?, level?, q? } — poll with
 * after=lastSeq for only-newer entries. → { entries: [{ seq, timestamp, level,
 * category, message, exception }], lastSeq } or null.
 */
export function getLogs(params = {}) {
  const qs = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) {
    if (v !== undefined && v !== null && v !== '') qs.set(k, v);
  }
  const query = qs.toString();
  return getJson(`/logs${query ? `?${query}` : ''}`);
}

// ---- map search / geocoding -------------------------------------------------

/**
 * Forward-geocode a place name or address to candidate coordinates via the
 * server's OSM Nominatim proxy. Returns an array of
 * { name, lat, lon, type, category } (empty array on no match, null on error).
 * Coordinate input is parsed client-side and does not call this.
 */
export function geocode(q) {
  return getJson(`/geocode?q=${encodeURIComponent(q)}&limit=6`);
}

// ---- operator map defaults (server-wide) ------------------------------------

/**
 * Admin-set server-wide defaults for the operator map settings: a flat
 * key→value object ({} when unset). Any authenticated user may read.
 */
export function getMapDefaults() {
  return getJson('/map-defaults');
}

/** Replace the server-wide operator map defaults (admin only). */
export function saveMapDefaults(body) {
  return sendJson('PUT', '/map-defaults', body);
}

// ---- elevation packages (DTED from Copernicus GLO-30, Admin → Elevation) ----

/** { maxTiles, jobs: [{ id, name, level, status, stage, tilesDone, … }] }. */
export function getElevationJobs() {
  return getJson('/elevation/jobs');
}

/** Body: { name, level (0|1|2), south, west, north, east, groups: [] }.
 *  Queues download → GDAL DTED conversion → data-package build. */
export function createElevationPackage(body) {
  return sendJson('POST', '/elevation/package', body);
}

export function cancelElevationJob(id) {
  return sendJson('POST', `/elevation/jobs/${encodeURIComponent(id)}/cancel`);
}

export function deleteElevationJob(id) {
  return sendJson('DELETE', `/elevation/jobs/${encodeURIComponent(id)}`);
}

/** Publish a finished job's cached DTED data as a data package (the build no
 *  longer auto-publishes). Returns { package, job }. */
export function publishElevationJobPackage(id) {
  return sendJson('POST', `/elevation/jobs/${encodeURIComponent(id)}/package`);
}

/** Fold a finished job's DTED into an EXISTING data package (merges + re-hashes
 *  the target). Returns { package, job }. */
export function addElevationJobToPackage(id, packageId) {
  return sendJson('POST', `/elevation/jobs/${encodeURIComponent(id)}/package/into`, { packageId });
}

/** Delete the data package a finished job produced (record + unshared blob);
 *  clears the job's packageId so it isn't offered twice. */
export function deleteElevationJobPackage(id) {
  return sendJson('DELETE', `/elevation/jobs/${encodeURIComponent(id)}/package`);
}

/** Wipe cached GeoTIFF/DTED tiles (409 while a job runs) → { freedBytes }. */
export function clearElevationCache() {
  return sendJson('DELETE', '/elevation/cache');
}

/** Attach a finished job's package to an existing mission (by name or id);
 *  subscribed devices get the ADD_CONTENT change and pull it over sync. */
export function addElevationJobToMission(id, mission) {
  return sendJson('POST', `/elevation/jobs/${encodeURIComponent(id)}/mission`, { mission });
}

/** Fleet-wide: ALL gateways' streamed daemon logs at once → { gateways: [...], combined }. */
export function getAllGatewayLogs() {
  return getJson(`/gateways/logs`);
}

/** Fleet-wide universal message audit across EVERY gateway, newest first.
 * direction=inbound|outbound, messageType=chat|position|nodeinfo|telemetry, gatewayId, limit. */
export function getAllGatewayMessages({ direction, messageType, gatewayId, limit } = {}) {
  const q = new URLSearchParams();
  if (direction) q.set('direction', direction);
  if (messageType) q.set('messageType', messageType);
  if (gatewayId) q.set('gatewayId', gatewayId);
  if (limit) q.set('limit', limit);
  const s = q.toString();
  return getJson(`/gateways/messages${s ? `?${s}` : ''}`);
}

/** Fleet-wide durable outbound mesh-chat queue across EVERY gateway, newest first. */
export function getAllGatewayChatQueue({ limit } = {}) {
  const q = new URLSearchParams();
  if (limit) q.set('limit', limit);
  const s = q.toString();
  return getJson(`/gateways/chat-queue${s ? `?${s}` : ''}`);
}
