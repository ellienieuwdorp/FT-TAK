// Map Studio — FT-TAK's built-in tile studio. Left sidebar: generate a vector
// map (Geofabrik region or a bounds box) via the Planetiler sidecar. Right
// sidebar: build jobs + generated packages + the unified tile sources. Output
// vector MBTiles carry building heights for the map's 3D Buildings layer and
// are servable at /api/mapstudio/tiles/<name>/{z}/{x}/{y}.pbf.

import { useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { QRCodeSVG } from 'qrcode.react';
import Panel from '../../components/Panel.jsx';
import { Field, SelectField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getMapStudioSources, getMapBuilds, createMapBuild, cancelMapBuild, getMapBuildLog,
  getMapPackages, deleteMapPackage, publishMapPackage, attachMapPackageToMission, getMissions,
  setMapPackageOverlay,
  getTileToken, regenerateTileToken, clearTileToken,
  getMapPackages3d, downloadMapPackage3d, publishMapPackage3d,
} from '../../api.js';

// A handful of common Geofabrik regions as presets; any valid Geofabrik path
// (e.g. "europe/netherlands") also works typed into the field. "planet" is the
// EXPLICIT whole-world source (~90GB download + a long build) — deliberately a
// typed/selected choice so a bounds box never pulls it by accident.
const REGION_PRESETS = [
  '', 'monaco', 'netherlands', 'belgium', 'great-britain', 'ireland-and-northern-ireland',
  'france', 'germany', 'switzerland', 'us/california', 'us/new-york', 'planet',
];

const fmtBytes = (n) => {
  const v = Number(n) || 0;
  if (v < 1024 * 1024) return `${(v / 1024).toFixed(0)} KB`;
  if (v < 1024 * 1024 * 1024) return `${(v / 1024 / 1024).toFixed(1)} MB`;
  return `${(v / 1024 / 1024 / 1024).toFixed(2)} GB`;
};

const STATE_CHIP = { queued: 'chip--warn', running: 'chip--warn', done: 'chip--ok', failed: 'chip--fault', unknown: 'chip--off' };

export default function MapStudio() {
  const confirm = useConfirm();
  const [sources, setSources] = useState([]);
  const [jobs, setJobs] = useState([]);
  const [packages, setPackages] = useState([]);
  const [missions, setMissions] = useState([]);
  const [pkgAttachFor, setPkgAttachFor] = useState(null); // package name whose mission picker is open
  const [pkgAttachSel, setPkgAttachSel] = useState('');
  const [packages3d, setPackages3d] = useState([]);
  const [form, setForm] = useState({ name: '', mode: 'region', format: 'vector', area: '', bounds: '', minZoom: 0, maxZoom: 14, full: false, overlayMode: 'auto' });
  const [feedback, setFeedback] = useState(null);
  const [atakImport, setAtakImport] = useState(null); // { name, link, descriptor } — QR target
  const [pkgMission, setPkgMission] = useState(''); // searchable mission picker in the import panel
  const [panelMsg, setPanelMsg] = useState(null); // { ok, msg } shown INSIDE the import panel
  const [tileToken, setTileToken] = useState(''); // tile-access token ('' = tiles open)
  const [busy, setBusy] = useState(false);
  const [logFor, setLogFor] = useState(null); // build id whose log panel is open
  const [logText, setLogText] = useState('');
  const [logMeta, setLogMeta] = useState(null); // { exists, bytes, truncated }
  const logBoxRef = useRef(null);
  const logPollRef = useRef(null);
  const navigate = useNavigate();

  const load = async () => {
    const [s, j, p, p3] = await Promise.all([getMapStudioSources(), getMapBuilds(), getMapPackages(), getMapPackages3d()]);
    if (Array.isArray(s)) setSources(s);
    if (Array.isArray(j)) setJobs(j);
    if (Array.isArray(p)) setPackages(p);
    if (Array.isArray(p3)) setPackages3d(p3);
  };

  useEffect(() => {
    load();
    getMissions().then((m) => { if (Array.isArray(m)) setMissions(m); });
    getTileToken().then((r) => { if (r) setTileToken(r.token || ''); });
    const t = setInterval(load, 4000); // builds take a while — poll status live
    return () => clearInterval(t);
  }, []);

  const regenToken = async () => {
    const res = await regenerateTileToken();
    if (res.ok) { setTileToken(res.body.token); setFeedback({ ok: true, msg: 'Tile access token set — tiles now stream only to devices that scanned a fresh QR.' }); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not set token.' });
  };
  const disableToken = async () => {
    const res = await clearTileToken();
    if (res.ok) { setTileToken(''); setFeedback({ ok: true, msg: 'Tile access token cleared — tiles are open again.' }); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not clear token.' });
  };

  // Live-tail the open build's log: pull once on open, then keep polling while
  // the build is still running (done/failed logs are static — one pull is enough).
  useEffect(() => {
    clearInterval(logPollRef.current);
    if (!logFor) { setLogText(''); setLogMeta(null); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getMapBuildLog(logFor);
      if (cancelled || !r) return;
      setLogText(r.log || '');
      setLogMeta({ exists: r.exists, bytes: r.bytes, truncated: r.truncated });
    };
    pull();
    const job = jobs.find((j) => j.id === logFor);
    if (job && (job.state === 'running' || job.state === 'queued')) {
      logPollRef.current = setInterval(pull, 2000);
    }
    return () => { cancelled = true; clearInterval(logPollRef.current); };
  }, [logFor, jobs]);

  // Newest output is at the TOP (like the audit pane), so keep the view pinned
  // there as new lines stream in.
  useEffect(() => {
    if (logBoxRef.current) logBoxRef.current.scrollTop = 0;
  }, [logText]);

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v?.target ? v.target.value : v }));

  const build = async () => {
    setFeedback(null);
    if (!form.name.trim()) { setFeedback({ ok: false, msg: 'Give the map a name.' }); return; }
    const body = {
      name: form.name.trim(),
      minZoom: Number(form.minZoom) || 0,
      maxZoom: Number(form.maxZoom) || 14,
      full: !!form.full,
    };
    // A region is always the data source; a bounds box just trims it to a slice.
    if (!form.area.trim()) { setFeedback({ ok: false, msg: 'Pick or type a Geofabrik region — the data source.' }); return; }
    body.area = form.area.trim();
    if (form.bounds.trim()) {
      if (!/^-?\d+(\.\d+)?(,-?\d+(\.\d+)?){3}$/.test(form.bounds.trim())) {
        setFeedback({ ok: false, msg: 'Trim box must be "minLon,minLat,maxLon,maxLat" (or blank for the whole region).' }); return;
      }
      body.bounds = form.bounds.trim();
    }
    body.format = form.format;
    // Base-layer mode only applies to vector packages (stamped into the mbtiles).
    if (form.format !== '3dbuildings') body.overlayMode = form.overlayMode || 'auto';
    setBusy(true);
    const res = await createMapBuild(body);
    setBusy(false);
    if (res.ok) { setFeedback({ ok: true, msg: `Build "${res.body?.name}" queued.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
  };

  // Hand this area to Offline Maps, which builds the raster MBTiles ATAK
  // actually imports (Map Studio's own output is vector — web-only). ATAK maps
  // are raster, so this needs a bounds box, not a Geofabrik region.
  const makeAtakMap = () => {
    setFeedback(null);
    const b = form.bounds.trim();
    if (!/^-?\d+(\.\d+)?(,-?\d+(\.\d+)?){3}$/.test(b)) {
      setFeedback({ ok: false, msg: 'Enter a Trim box (minLon,minLat,maxLon,maxLat) first — ATAK basemaps are raster tiles built from the box area.' });
      return;
    }
    const [minLon, minLat, maxLon, maxLat] = b.split(',').map(Number);
    navigate('/admin/offlinemaps', {
      state: { prefill: { name: form.name.trim() || 'atak-map', minLon, minLat, maxLon, maxLat } },
    });
  };

  // Same as "Make ATAK map" but for an ALREADY-built package: use its stored
  // bounds ([west, south, east, north] from the MBTiles) instead of the form.
  const makeAtakMapForPackage = (p) => {
    setFeedback(null);
    const b = p.bounds;
    if (!Array.isArray(b) || b.length !== 4) {
      setFeedback({ ok: false, msg: `No bounds stored on "${p.name}" — rebuild it to make an ATAK map from it.` });
      return;
    }
    const [minLon, minLat, maxLon, maxLat] = b;
    navigate('/admin/offlinemaps', {
      state: { prefill: { name: p.name, minLon, minLat, maxLon, maxLat } },
    });
  };

  // Stream a package's OpenMapTiles vector tiles into ATAK as 3D buildings
  // (render_height extrusion) via the ATAK vector-streaming descriptor — the
  // map-room approach. Copies the tak:// import deep link; ATAK can also import
  // the descriptor URL directly (Import Manager -> URL).
  const atakVectorImport = async (p) => {
    setFeedback(null);
    setPanelMsg(null);
    setPkgMission('');
    // Embed the tile-access token so the device's descriptor + tile fetches carry
    // ?key=… past the gate (no token set → plain URL, tiles open).
    const key = tileToken ? `?key=${encodeURIComponent(tileToken)}` : '';
    const descriptor = `${window.location.origin}/api/mapstudio/atak/${encodeURIComponent(p.name)}/descriptor.json${key}`;
    const link = `tak://com.atakmap.app/import?url=${encodeURIComponent(descriptor)}`;
    setAtakImport({ name: p.name, link, descriptor }); // show the scannable QR
    try {
      await navigator.clipboard.writeText(link);
      setFeedback({ ok: true, msg: `ATAK import link for "${p.name}" copied — scan the QR with the device, or in ATAK: Import Manager → URL.` });
    } catch {
      setFeedback({ ok: true, msg: `Scan the QR with the device, or in ATAK: Import Manager → URL → ${descriptor}` });
    }
  };

  const removeBuild = async (id) => { await cancelMapBuild(id); load(); };
  const removePackage = async (name) => {
    if (await confirm(`Delete package "${name}"?`)) { await deleteMapPackage(name); load(); }
  };

  // Publish a vector/3D-buildings package as a data package (vector tiles +
  // StreamingTiles descriptor) so it can be downloaded or synced like any other.
  const publishPkg = async (name) => {
    setPanelMsg({ ok: true, msg: `Publishing "${name}"…` });
    const res = await publishMapPackage(name);
    const msg = res.ok
      ? { ok: true, msg: `Published "${name}" as data package ${res.body?.package?.name || name} — see the Data Packages page.` }
      : { ok: false, msg: res.body?.error || `Packaging failed (HTTP ${res.status || '—'}).` };
    setFeedback(msg);
    setPanelMsg(msg);
  };

  const attachPkgMission = async (name, mission) => {
    const m = (mission || '').trim();
    if (!m) return;
    setPanelMsg({ ok: true, msg: `Adding "${name}" to ${m}…` });
    const res = await attachMapPackageToMission(name, m);
    setPkgAttachFor(null);
    setPkgAttachSel('');
    const msg = res.ok
      ? { ok: true, msg: `Added "${name}" to mission ${res.body?.mission || m} — subscribed devices pull it over sync.` }
      : { ok: false, msg: res.body?.error || `Attach failed (HTTP ${res.status || '—'}).` };
    setFeedback(msg);
    setPanelMsg(msg);
    if (res.ok) setPkgMission('');
  };

  // Per-set ATAK base layer: auto (derive from content) / overlay (transparent
  // over the device imagery — fixes a grey map) / base (standalone).
  const setPkgOverlay = async (name, mode) => {
    const res = await setMapPackageOverlay(name, mode);
    const label = { auto: 'Auto', overlay: 'Overlay (over imagery)', base: 'Base map' }[mode] || mode;
    const msg = res.ok
      ? { ok: true, msg: `"${name}" base layer set to ${label} — re-import into ATAK to apply.` }
      : { ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` };
    setFeedback(msg);
    setPanelMsg(msg);
    if (res.ok) load();
  };

  const publishPackage3d = async (name) => {
    setFeedback(null);
    const res = await publishMapPackage3d(name);
    if (res.ok) { setFeedback({ ok: true, msg: `Published "${name}" as a data package.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
  };

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Map Studio</h1>
        <div className="page-head__sub">Built-in tile server · generate &amp; package vector maps</div>
      </div>

      <div className="studio">
        {/* LEFT: generate */}
        <div className="studio__col">
          <Panel title="Generate map">
            <div className="form">
              <Field label="Map name" value={form.name} onChange={set('name')} placeholder="ao-north" />
              <label className="field">
                <span className="field__label">Region (Geofabrik) — the data source</span>
                <input className="field__input" list="mapstudio-regions" value={form.area}
                  onChange={set('area')} placeholder="netherlands, germany, europe/netherlands…" />
                <datalist id="mapstudio-regions">
                  {REGION_PRESETS.filter(Boolean).map((r) => <option key={r} value={r} />)}
                </datalist>
              </label>
              <Field
                label="Trim to a box (optional)"
                value={form.bounds} onChange={set('bounds')}
                placeholder="blank = whole region · or minLon,minLat,maxLon,maxLat for just a slice"
              />
              <SelectField
                label="Output"
                value={form.format === '3dbuildings' ? '3dbuildings' : (form.full ? 'vector-full' : 'vector-buildings')}
                onChange={(v) => setForm((f) => ({
                  ...f,
                  format: v === '3dbuildings' ? '3dbuildings' : 'vector',
                  full: v === 'vector-full',
                }))}
                options={[
                  { value: 'vector-buildings', label: 'Vector tiles — 3D buildings overlay only (small)' },
                  { value: 'vector-full', label: 'Vector tiles — full base map (standalone in ATAK/web)' },
                  { value: '3dbuildings', label: '3D buildings package (3D Tiles + ATAK overlay)' },
                ]}
              />
              <div className="video-tool__grid2">
                <Field label="Min zoom" type="number" value={form.minZoom} onChange={set('minZoom')} />
                <Field label="Max zoom" type="number" value={form.maxZoom} onChange={set('maxZoom')} />
              </div>
              {form.format !== '3dbuildings' && (
                <SelectField
                  label="ATAK base layer"
                  value={form.overlayMode || 'auto'}
                  onChange={set('overlayMode')}
                  options={[
                    { value: 'auto', label: 'Auto — overlay if buildings-only, base if a full map' },
                    { value: 'overlay', label: 'Overlay — transparent over the device imagery (no grey)' },
                    { value: 'base', label: 'Base map — standalone (grey outside its coverage)' },
                  ]}
                />
              )}
              <div className="form-actions">
                <button className="btn" type="button" disabled={busy} onClick={build}>
                  {busy ? 'Queuing…' : 'Build map'}
                </button>
                <button
                  className="btn btn--ghost"
                  type="button"
                  onClick={makeAtakMap}
                  title="Build a raster MBTiles for ATAK from this area via Offline Maps — then download it, publish a data package, or push it straight to a mission"
                >
                  Make ATAK Map (Offline)
                </button>
                {feedback && (
                  <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                    {feedback.msg}
                  </span>
                )}
              </div>
              {atakImport && (
                <div className="studio__row" style={{ display: 'flex', gap: 16, alignItems: 'center', flexWrap: 'wrap', marginTop: 4 }}>
                  <div style={{ background: '#fff', padding: 10, borderRadius: 8, lineHeight: 0 }}>
                    <QRCodeSVG value={atakImport.link} size={168} level="M" marginSize={1} />
                  </div>
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 8, minWidth: 220, flex: 1 }}>
                    <div><b>Scan in ATAK</b> — opens Import Manager and streams <b>{atakImport.name}</b> as 3D buildings.</div>
                    <div className="data-table__mono" style={{ wordBreak: 'break-all', fontSize: 11, opacity: 0.7 }}>{atakImport.descriptor}</div>
                    <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap', alignItems: 'center' }}>
                      <button type="button" className="toggle-btn toggle-btn--off" onClick={() => navigator.clipboard?.writeText(atakImport.link)}>Copy link</button>
                      <input
                        className="field__input"
                        list="pkg-mission-list"
                        style={{ height: 30, padding: '0 6px', maxWidth: 150 }}
                        placeholder={missions.length === 0 ? 'No missions' : 'Search mission…'}
                        disabled={missions.length === 0}
                        value={pkgMission}
                        onChange={(e) => setPkgMission(e.target.value)}
                        onKeyDown={(e) => { if (e.key === 'Enter' && pkgMission.trim()) attachPkgMission(atakImport.name, pkgMission); }}
                      />
                      <datalist id="pkg-mission-list">
                        {missions.map((m) => <option key={m.id || m.name} value={m.name} />)}
                      </datalist>
                      <button type="button" className="toggle-btn toggle-btn--off" disabled={!pkgMission.trim()} onClick={() => attachPkgMission(atakImport.name, pkgMission)}>Add to mission</button>
                      <button type="button" className="toggle-btn toggle-btn--off" onClick={() => publishPkg(atakImport.name)}>Add to data package</button>
                      <button type="button" className="toggle-btn toggle-btn--off" onClick={() => setAtakImport(null)}>Close</button>
                    </div>
                    {panelMsg && (
                      <div className={`form-feedback ${panelMsg.ok ? 'form-feedback--ok' : 'form-feedback--error'}`} style={{ marginTop: 6 }}>
                        {panelMsg.msg}
                      </div>
                    )}
                  </div>
                </div>
              )}
              <p className="note">
                Builds run in the Map Builder sidecar (Planetiler). Output is <b>vector</b> tiles with
                building heights — enable <b>3D Buildings</b> on the map once a package is ready.
                For an <b>ATAK basemap</b>, use <b>Make ATAK map</b>: it hands this area to Offline Maps,
                which builds a raster <code>.mbtiles</code> ATAK imports — and can publish it as a data
                package or push it to a mission on the fly. Large regions take minutes and need disk + RAM.
              </p>
            </div>
          </Panel>

          <Panel title={`Tile sources · ${sources.length}`}>
            <div className="form">
              {sources.length === 0 && <span className="page-head__sub">No sources.</span>}
              {sources.map((s) => (
                <div key={s.id} className="studio__row">
                  <span className="data-table__mono">{s.id}</span>
                  <span className="page-head__sub">{s.label} · z{s.maxZoom}</span>
                </div>
              ))}
              <p className="note">All map sources are cached and served through the built-in tile server.</p>
            </div>
          </Panel>

          <Panel title="Tile security">
            <div className="form">
              <div className="studio__row" style={{ alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
                <span className={`chip ${tileToken ? 'chip--ok' : 'chip--off'}`}>
                  {tileToken ? 'Locked' : 'Open'}
                </span>
                <span className="data-table__mono" style={{ fontSize: 11, wordBreak: 'break-all', flex: 1, minWidth: 140 }}>
                  {tileToken || '— no token — tiles are public —'}
                </span>
              </div>
              <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                <button type="button" className="btn btn--sm" onClick={regenToken}>
                  {tileToken ? 'Regenerate token' : 'Generate token'}
                </button>
                {tileToken && (
                  <button type="button" className="toggle-btn toggle-btn--off" onClick={disableToken}>Disable (open tiles)</button>
                )}
              </div>
              <p className="note">
                Set an access token to lock the Map Studio vector tiles &amp; ATAK descriptor to your
                devices — the token is embedded in each <b>to ATAK (3D)</b> import link (<code>?key=</code>),
                so only a device that scanned a current QR can stream. The web console streams via its own
                login. <b>Regenerating</b> invalidates old QR links — re-share them. Empty = open to anyone.
              </p>
            </div>
          </Panel>
        </div>

        {/* RIGHT: jobs + packages */}
        <div className="studio__col">
          <Panel title={`Builds · ${jobs.length}`}>
            <div className="form" style={{ display: 'flex', flexDirection: 'column', gap: 0 }}>
              {jobs.length === 0 && <span className="page-head__sub">No builds yet.</span>}
              {jobs.map((j, idx) => (
                <div key={j.id} className="studio__row" style={{ display: 'flex', flexDirection: 'column', alignItems: 'stretch', gap: 6,
                  borderTop: idx ? '1px solid var(--border, #30363d)' : 'none', paddingTop: idx ? 12 : 0, marginTop: idx ? 12 : 0 }}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                    <span className={`chip ${STATE_CHIP[j.state] || 'chip--off'}`}>
                      <span className="chip__dot" />{j.state.toUpperCase()}
                    </span>
                    <span
                      className={`chip ${j.format === '3dbuildings' ? 'chip--blue' : 'chip--brand'}`}
                      title={j.format === '3dbuildings'
                        ? '3D Tiles + KML overlay — a downloadable package, not streamed'
                        : 'Vector tiles — streamed live, not a downloadable offline map'}
                    >
                      {j.format === '3dbuildings' ? '3D BUILDINGS' : 'VECTOR'}
                    </span>
                    <span className="data-table__mono">{j.name}</span>
                    <span className="page-head__sub">{j.area || j.bounds || ''}{j.detail ? ` · ${j.detail}` : ''}</span>
                  </div>
                  <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                    <button type="button" className="toggle-btn toggle-btn--off" onClick={() => setLogFor(logFor === j.id ? null : j.id)}>
                      {logFor === j.id ? 'Hide log' : j.state === 'failed' ? 'Why it failed' : 'Log'}
                    </button>
                    <button type="button" className="toggle-btn toggle-btn--off" onClick={() => removeBuild(j.id)}>✕ Remove</button>
                  </div>
                  {logFor === j.id && (
                    <pre
                      ref={logBoxRef}
                      style={{
                        maxHeight: 260, overflow: 'auto', margin: 0, padding: 10, borderRadius: 6,
                        background: 'rgba(0,0,0,0.35)', fontSize: 11, lineHeight: 1.45,
                        whiteSpace: 'pre-wrap', wordBreak: 'break-word',
                      }}
                    >
                      {logText
                        ? logText.split('\n').reverse().join('\n') // newest line first
                        : (logMeta && !logMeta.exists
                          ? 'No log yet — the build hasn’t started writing output.'
                          : 'Loading…')}
                      {logText && logMeta?.truncated ? '\n— older output truncated (last 256 KB) —' : ''}
                    </pre>
                  )}
                </div>
              ))}
            </div>
          </Panel>

          <Panel title={`Streaming packages · ${packages.length}`}>
            <div className="form" style={{ display: 'flex', flexDirection: 'column', gap: 0 }}>
              {packages.length === 0 && <span className="page-head__sub">No streaming packages built yet.</span>}
              {packages.map((p, idx) => (
                <div key={p.name} className="studio__row" style={{ display: 'flex', flexDirection: 'column', alignItems: 'stretch', gap: 6,
                  borderTop: idx ? '1px solid var(--border, #30363d)' : 'none', paddingTop: idx ? 12 : 0, marginTop: idx ? 12 : 0 }}>
                  <div style={{ display: 'flex', alignItems: 'baseline', gap: 8, flexWrap: 'wrap' }}>
                    <span className="data-table__mono">{p.name}</span>
                    <span className="page-head__sub">{fmtBytes(p.sizeBytes)}</span>
                  </div>
                  {p.tileCount > 0 ? (
                    <span style={{ display: 'inline-flex', gap: 6, flexWrap: 'wrap', alignItems: 'center' }}>
                      <span className="chip chip--ok">Web ✓</span>
                      <span className="chip chip--ok">ATAK ✓</span>
                      <span className="page-head__sub" style={{ fontSize: 11 }}>
                        {p.tileCount.toLocaleString()} tiles · z{p.tileMinZoom}–{p.tileMaxZoom} · {p.buildingsOnly ? '3D buildings (overlay)' : 'full map'}
                      </span>
                    </span>
                  ) : (
                    <span style={{ display: 'inline-flex', gap: 6, alignItems: 'center' }}>
                      <span className="chip chip--fault">No data</span>
                      <span className="page-head__sub" style={{ fontSize: 11 }}>build produced no tiles — nothing to show on the web map or stream to ATAK</span>
                    </span>
                  )}
                  <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                    <a className="toggle-btn toggle-btn--off" href={`/api/mapstudio/tiles/${encodeURIComponent(p.name)}/${p.sample ? `${p.sample.z}/${p.sample.x}/${p.sample.y}` : '0/0/0'}.pbf`} target="_blank" rel="noopener" title="Open a real sample tile (building packages only carry data at high zoom)">tiles</a>
                    <button type="button" className="toggle-btn toggle-btn--off" onClick={() => makeAtakMapForPackage(p)} title="Build a raster ATAK map (Offline Maps) from this package's area" disabled={!Array.isArray(p.bounds)}>Make ATAK Map (Offline)</button>
                    <button
                      type="button"
                      className="toggle-btn toggle-btn--off"
                      disabled={!p.tileCount}
                      title={p.tileCount ? 'Stream these buildings into ATAK as 3D vector (render_height extrusion) — copies the tak:// import link' : 'No tiles in this package — nothing to stream to ATAK'}
                      onClick={() => atakVectorImport(p)}
                    >
                      to ATAK (3D)
                    </button>
                    {!!p.tileCount && (
                      <span
                        style={{ display: 'inline-flex', gap: 4, alignItems: 'center' }}
                        title="ATAK base layer — Auto derives from content; Overlay draws the tiles transparently over the device's imagery (fixes a grey map where coverage is partial); Base is a standalone map."
                      >
                        <span className="page-head__sub" style={{ fontSize: 11 }}>Base:</span>
                        <select
                          className="field__input"
                          style={{ height: 28, padding: '0 6px', maxWidth: 140 }}
                          value={p.overlayMode || 'auto'}
                          onChange={(e) => setPkgOverlay(p.name, e.target.value)}
                        >
                          <option value="auto">Auto ({p.buildingsOnly ? 'overlay' : 'base'})</option>
                          <option value="overlay">Overlay</option>
                          <option value="base">Base map</option>
                        </select>
                      </span>
                    )}
                    <button type="button" className="toggle-btn toggle-btn--off" onClick={() => publishPkg(p.name)} title="Package as a data package ATAK can import/download (vector tiles + ATAK StreamingTiles descriptor)">To data package</button>
                    {pkgAttachFor === p.name ? (
                      <span style={{ display: 'inline-flex', gap: 6, alignItems: 'center' }}>
                        <select
                          className="field__input"
                          style={{ height: 28, padding: '0 6px', maxWidth: 150 }}
                          value={pkgAttachSel}
                          onChange={(e) => setPkgAttachSel(e.target.value)}
                        >
                          <option value="">Mission…</option>
                          {missions.map((m) => <option key={m.id || m.name} value={m.name}>{m.name}</option>)}
                        </select>
                        <button type="button" className="toggle-btn toggle-btn--off" disabled={!pkgAttachSel} onClick={() => attachPkgMission(p.name, pkgAttachSel)}>Add</button>
                        <button type="button" className="toggle-btn toggle-btn--off" onClick={() => { setPkgAttachFor(null); setPkgAttachSel(''); }}>✕</button>
                      </span>
                    ) : (
                      <button
                        type="button"
                        className="toggle-btn toggle-btn--off"
                        disabled={missions.length === 0}
                        title={missions.length === 0 ? 'No missions yet' : 'Publish (if needed) + add to a mission'}
                        onClick={() => { setPkgAttachFor(p.name); setPkgAttachSel(''); }}
                      >
                        Add to mission
                      </button>
                    )}
                    <button type="button" className="toggle-btn toggle-btn--off" onClick={() => removePackage(p.name)}>Delete</button>
                  </div>
                </div>
              ))}
              <p className="note">
                <b>Vectors</b> are vector tile sets served by the built-in <b>streaming tile server</b>
                (<code>/api/mapstudio/tiles/&lt;name&gt;/&#123;z&#125;/&#123;x&#125;/&#123;y&#125;.pbf</code>): the web map&apos;s
                3D&nbsp;Buildings layer renders from them, and <b>to ATAK (3D)</b> streams them live to ATAK.
                To hand ATAK a file it <i>imports/downloads</i>, use <b>To data package</b> (or <b>Make ATAK map</b> for a raster basemap).
              </p>
            </div>
          </Panel>

          <Panel title={`3D buildings packages · ${packages3d.length}`}>
            <div className="form">
              {packages3d.length === 0 && <span className="page-head__sub">No 3D buildings packages built yet.</span>}
              {packages3d.map((p) => (
                <div key={p.name} className="studio__row">
                  <span className="data-table__mono">{p.name}</span>
                  <span className="page-head__sub">{fmtBytes(p.sizeBytes)}{p.builtAt ? ` · ${new Date(p.builtAt).toLocaleString()}` : ''}</span>
                  <span style={{ flex: 1 }} />
                  <button type="button" className="toggle-btn toggle-btn--off" onClick={() => downloadMapPackage3d(p.name)}>Download</button>
                  <button type="button" className="toggle-btn toggle-btn--off" onClick={() => publishPackage3d(p.name)}>Publish as data package</button>
                </div>
              ))}
              <p className="note">Zipped <b>3D Tiles</b> for the web map plus an <b>ATAK overlay</b> — download it or publish it as a data package to share with the field.</p>
            </div>
          </Panel>
        </div>
      </div>
    </>
  );
}
