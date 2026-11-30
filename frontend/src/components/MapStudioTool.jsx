// Map Studio — the content of the right-side roster "Studio" tab (see
// docs/OPERATOR-MAP-TOOLS.md). FT-TAK's built-in tile studio: name a map, pick a
// Geofabrik region (searchable) or draw/grab a bounds box, and build either
// streamed vector tiles (building heights included) or a downloadable
// 3D-buildings package, via the Planetiler sidecar — and manage the resulting
// packages. The Roster hosts this as a tab; `map` is the live MapLibre instance
// (null until the style loads) used for draw-on-map / use-current-view.

import { useEffect, useRef, useState } from 'react';
import { QRCodeSVG } from 'qrcode.react';
import {
  getMapStudioSources, getMapBuilds, createMapBuild, cancelMapBuild,
  getMapPackages, deleteMapPackage, getMapBuildLog, getMapStudioAgent, getTileToken,
  getMapPackages3d, downloadMapPackage3d,
} from '../api.js';
import { SelectField } from './Field.jsx';
import { useConfirm } from './ConfirmDialog.jsx';

// Common Geofabrik area slugs for the search box. The combobox also accepts any
// typed value, so anything Geofabrik/Planetiler knows (e.g. "bremen",
// "us/texas") works even if it isn't listed here.
const REGION_PRESETS = [
  'monaco', 'netherlands', 'belgium', 'luxembourg', 'great-britain',
  'ireland-and-northern-ireland', 'france', 'germany', 'switzerland', 'austria',
  'italy', 'spain', 'portugal', 'denmark', 'norway', 'sweden', 'finland',
  'iceland', 'poland', 'czech-republic', 'slovakia', 'hungary', 'romania',
  'bulgaria', 'greece', 'croatia', 'slovenia', 'serbia', 'albania', 'estonia',
  'latvia', 'lithuania', 'ukraine', 'malta', 'cyprus',
  'canada', 'mexico', 'us/california', 'us/new-york', 'us/texas', 'us/florida',
  'us/washington', 'brazil', 'argentina', 'chile', 'colombia',
  'australia', 'new-zealand', 'japan', 'south-korea', 'india', 'indonesia',
  'china', 'turkey', 'israel-and-palestine', 'south-africa', 'morocco', 'egypt',
  'kenya', 'nigeria',
  'africa', 'asia', 'australia-oceania', 'central-america', 'europe',
  'north-america', 'south-america',
];

const fmtBytes = (n) => {
  const v = Number(n) || 0;
  if (v < 1048576) return `${(v / 1024).toFixed(0)} KB`;
  if (v < 1073741824) return `${(v / 1048576).toFixed(1)} MB`;
  return `${(v / 1073741824).toFixed(2)} GB`;
};
const STATE_CHIP = { queued: 'chip--warn', running: 'chip--warn', done: 'chip--ok', failed: 'chip--off', unknown: 'chip--off' };
const tilesUrl = (name) => `${window.location.origin}/api/mapstudio/tiles/${encodeURIComponent(name)}/{z}/{x}/{y}.pbf`;

// "3s ago" / "2m ago" from an ISO timestamp — the build heartbeat.
const ago = (iso) => {
  if (!iso) return null;
  const t = Date.parse(iso);
  if (!Number.isFinite(t)) return null;
  const s = Math.max(0, Math.round((Date.now() - t) / 1000));
  if (s < 60) return `${s}s ago`;
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  return `${Math.floor(s / 3600)}h ago`;
};

export default function MapStudioContent({ map }) {
  const confirm = useConfirm();
  const [sources, setSources] = useState([]);
  const [jobs, setJobs] = useState([]);
  const [packages, setPackages] = useState([]);
  const [packages3d, setPackages3d] = useState([]);
  const [form, setForm] = useState({ name: '', mode: 'region', area: '', bounds: '', minZoom: 0, maxZoom: 14, format: 'vector', full: false });
  const [regionText, setRegionText] = useState(''); // the searchable region combobox input
  const [regionMenu, setRegionMenu] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const [drawing, setDrawing] = useState(false);
  const [menu, setMenu] = useState(null); // { x, y, kind:'build'|'package', item }
  const [agent, setAgent] = useState(null); // mapbuilder sidecar liveness { online, ageSeconds, building }
  const [logFor, setLogFor] = useState(null); // build id whose log modal is open
  const [logText, setLogText] = useState('');
  const [tileToken, setTileToken] = useState(''); // tile-access token ('' = open) — embedded in the ATAK QR
  const [qr, setQr] = useState(null); // { name, link, descriptor } — ATAK import QR
  const [tick, setTick] = useState(0); // re-render so "updated Xs ago" stays fresh
  const drawRef = useRef(null);

  const load = async () => {
    const [s, j, p, p3, a] = await Promise.all([
      getMapStudioSources(), getMapBuilds(), getMapPackages(), getMapPackages3d(), getMapStudioAgent(),
    ]);
    if (Array.isArray(s)) setSources(s);
    if (Array.isArray(j)) setJobs(j);
    if (Array.isArray(p)) setPackages(p);
    if (Array.isArray(p3)) setPackages3d(p3);
    if (a) setAgent(a);
  };

  // Live-tail the open build's log: pull on open, then poll while it runs.
  useEffect(() => {
    if (!logFor) { setLogText(''); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getMapBuildLog(logFor);
      if (cancelled || !r) return;
      setLogText(r.log || (r.exists ? '' : 'No output yet — the build agent hasn’t written to this log.'));
    };
    pull();
    const job = jobs.find((j) => j.id === logFor);
    const t = (job && (job.state === 'running' || job.state === 'queued')) ? setInterval(pull, 2000) : null;
    return () => { cancelled = true; if (t) clearInterval(t); };
  }, [logFor, jobs]);

  // Poll while mounted (the Roster only mounts this while the Studio tab is open).
  useEffect(() => {
    load();
    getTileToken().then((r) => { if (r) setTileToken(r.token || ''); });
    const t = setInterval(load, 4000);
    const ht = setInterval(() => setTick((n) => n + 1), 1000); // heartbeat clock
    return () => { clearInterval(t); clearInterval(ht); };
  }, []);

  const set = (k, v) => setForm((f) => ({ ...f, [k]: v }));

  // ---- bounds box: "use current view" or draw a rectangle on the map ----
  const disarmDraw = () => {
    const d = drawRef.current;
    drawRef.current = null;
    setDrawing(false);
    if (!d || !map) return;
    map.off('mousedown', d.down); map.off('mousemove', d.move); map.off('mouseup', d.up);
    if (map.getLayer('studio-draw-fill')) map.removeLayer('studio-draw-fill');
    if (map.getLayer('studio-draw-line')) map.removeLayer('studio-draw-line');
    if (map.getSource('studio-draw')) map.removeSource('studio-draw');
    if (d.dragWasEnabled) map.dragPan.enable();
    try { map.getCanvas().style.cursor = ''; } catch { /* map gone */ }
  };

  const armDraw = () => {
    if (!map) return;
    if (drawRef.current) { disarmDraw(); return; }
    const dragWasEnabled = map.dragPan.isEnabled();
    map.dragPan.disable();
    map.getCanvas().style.cursor = 'crosshair';
    let start = null;
    const rectFC = (a, b) => ({
      type: 'FeatureCollection',
      features: [{ type: 'Feature', properties: {}, geometry: { type: 'Polygon', coordinates: [[
        [a.lng, a.lat], [b.lng, a.lat], [b.lng, b.lat], [a.lng, b.lat], [a.lng, a.lat],
      ]] } }],
    });
    const ensure = (data) => {
      const src = map.getSource('studio-draw');
      if (src) { src.setData(data); return; }
      map.addSource('studio-draw', { type: 'geojson', data });
      map.addLayer({ id: 'studio-draw-fill', type: 'fill', source: 'studio-draw', paint: { 'fill-color': '#28c3b8', 'fill-opacity': 0.15 } });
      map.addLayer({ id: 'studio-draw-line', type: 'line', source: 'studio-draw', paint: { 'line-color': '#28c3b8', 'line-width': 2, 'line-dasharray': [2, 1] } });
    };
    const down = (e) => { start = e.lngLat; ensure(rectFC(start, start)); };
    const move = (e) => { if (start) ensure(rectFC(start, e.lngLat)); };
    const up = (e) => {
      if (!start) return;
      const a = start; const b = e.lngLat;
      const r = (x) => Number(x).toFixed(4);
      set('bounds', `${r(Math.min(a.lng, b.lng))},${r(Math.min(a.lat, b.lat))},${r(Math.max(a.lng, b.lng))},${r(Math.max(a.lat, b.lat))}`);
      set('mode', 'bounds');
      disarmDraw();
    };
    map.on('mousedown', down); map.on('mousemove', move); map.on('mouseup', up);
    drawRef.current = { down, move, up, dragWasEnabled };
    setDrawing(true);
  };

  const useMapView = () => {
    try {
      const b = map?.getBounds?.();
      if (!b) return;
      const r = (n) => Number(n).toFixed(4);
      set('bounds', `${r(b.getWest())},${r(b.getSouth())},${r(b.getEast())},${r(b.getNorth())}`);
      set('mode', 'bounds');
    } catch { /* map not ready */ }
  };

  // Tear the draw mode down when the tab unmounts.
  useEffect(() => () => disarmDraw(), []); // eslint-disable-line react-hooks/exhaustive-deps

  // Dismiss the right-click menu on a click outside it / scroll. The same-tick
  // guard is essential: a Mac trackpad ctrl-click / two-finger tap fires BOTH
  // contextmenu AND click, so without it the menu closes the instant it opens.
  useEffect(() => {
    if (!menu) return undefined;
    const openedAt = Date.now();
    const close = (e) => {
      if (Date.now() - openedAt < 50) return; // ignore the opening gesture
      if (e.type === 'click' && e.target.closest?.('.map-menu')) return; // let the item act first
      setMenu(null);
    };
    window.addEventListener('click', close);
    window.addEventListener('scroll', close, true);
    return () => { window.removeEventListener('click', close); window.removeEventListener('scroll', close, true); };
  }, [menu]);

  const build = async () => {
    setFeedback(null);
    if (!form.name.trim()) { setFeedback({ ok: false, msg: 'Name the map.' }); return; }
    const body = {
      name: form.name.trim(), minZoom: Number(form.minZoom) || 0, maxZoom: Number(form.maxZoom) || 14,
      full: !!form.full, format: form.format,
    };
    // A region is always the data source; the box just trims it to a slice.
    if (!form.area.trim()) { setFeedback({ ok: false, msg: 'Pick a region — the data source (type "planet" for the whole world).' }); return; }
    body.area = form.area.trim();
    if (form.bounds.trim()) {
      if (!/^-?\d+(\.\d+)?(,-?\d+(\.\d+)?){3}$/.test(form.bounds.trim())) {
        setFeedback({ ok: false, msg: 'Trim box must be W,S,E,N — or clear it to build the whole region.' }); return;
      }
      body.bounds = form.bounds.trim();
    }
    setBusy(true);
    const res = await createMapBuild(body);
    setBusy(false);
    if (res.ok) { setFeedback({ ok: true, msg: `"${res.body?.name}" queued.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
  };

  const rq = regionText.trim().toLowerCase();
  const regionMatches = rq ? REGION_PRESETS.filter((r) => r.includes(rq)) : REGION_PRESETS;

  const rowMenu = (e, kind, item) => {
    e.preventDefault(); e.stopPropagation();
    setMenu({ x: e.clientX, y: e.clientY, kind, item });
  };

  // Build the ATAK 3D-vector import link (with the tile key, if set) for a
  // streaming package and pop the QR; also copies the link to the clipboard.
  const showQr = (name) => {
    const key = tileToken ? `?key=${encodeURIComponent(tileToken)}` : '';
    const descriptor = `${window.location.origin}/api/mapstudio/atak/${encodeURIComponent(name)}/descriptor.json${key}`;
    const link = `tak://com.atakmap.app/import?url=${encodeURIComponent(descriptor)}`;
    navigator.clipboard?.writeText(link);
    setQr({ name, link, descriptor });
  };

  return (
    <div className="studio-tab">
      <p className="studio-panel__note" style={{ margin: '0 0 4px' }}>
        Generate <b>vector tiles</b> (streamed live, not downloaded) for the web map's 3D
        buildings and ATAK streaming, or a <b>3D-buildings package</b> (a downloadable
        extruded-footprint file for offline/data-package use — pick it under Output
        below). Need a full offline, ATAK-importable basemap instead? Use
        <b> Download Offline Map</b> (map toolbar) or Admin → Offline Maps.
      </p>

      {/* ---- Generate ---- */}
      <div className="studio-panel__sec" style={{ marginTop: 8 }}>Generate</div>
      <label className="field"><span className="field__label">Map name</span>
        <input className="field__input" value={form.name} onChange={(e) => set('name', e.target.value)} placeholder="ao-north" />
      </label>
      <label className="field"><span className="field__label">Region (Geofabrik) — data source</span>
        <div className="studio-combo">
          <input
            className="field__input"
            value={regionText}
            placeholder="search region… e.g. netherlands, germany"
            onFocus={() => setRegionMenu(true)}
            onBlur={() => setTimeout(() => setRegionMenu(false), 120)}
            onChange={(e) => { setRegionText(e.target.value); set('area', e.target.value); setRegionMenu(true); }}
            onKeyDown={(e) => {
              if (e.key === 'Enter') {
                const first = regionMatches[0];
                if (first) { e.preventDefault(); setRegionText(first); set('area', first); setRegionMenu(false); }
              } else if (e.key === 'Escape') { setRegionMenu(false); }
            }}
          />
          {regionMenu && (
            <div className="studio-combo__menu">
              {regionMatches.map((r) => (
                <button
                  key={r} type="button" className="studio-combo__opt"
                  onMouseDown={(e) => { e.preventDefault(); setRegionText(r); set('area', r); setRegionMenu(false); }}
                >{r}</button>
              ))}
              {regionMatches.length === 0 && (
                <div className="studio-combo__empty">No preset match — “{regionText.trim()}” is used as a custom Geofabrik area.</div>
              )}
            </div>
          )}
        </div>
      </label>

      <label className="field"><span className="field__label">Trim to a box (optional)</span>
        <input className="field__input" value={form.bounds} onChange={(e) => set('bounds', e.target.value)} placeholder="blank = whole region · or draw/use view below" />
        <div className="studio-panel__draw">
          <button type="button" className={`btn btn--sm ${drawing ? '' : 'btn--ghost'}`} onClick={armDraw}>{drawing ? '◻ Drawing… (drag the map)' : '✏ Draw box on map'}</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={useMapView}>⬓ Use view</button>
          {form.bounds.trim() && <button type="button" className="btn btn--ghost btn--sm" onClick={() => set('bounds', '')}>✕ Clear box</button>}
        </div>
      </label>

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

      <div className="studio-panel__grid2" style={{ marginTop: 10 }}>
        <label className="field"><span className="field__label">Min zoom</span>
          <input className="field__input" type="number" value={form.minZoom} onChange={(e) => set('minZoom', e.target.value)} /></label>
        <label className="field"><span className="field__label">Max zoom</span>
          <input className="field__input" type="number" value={form.maxZoom} onChange={(e) => set('maxZoom', e.target.value)} /></label>
      </div>
      <div className="form-actions" style={{ marginTop: 10 }}>
        <button className="btn" type="button" disabled={busy} onClick={build}>
          {busy ? 'Queuing…' : form.format === '3dbuildings' ? 'Build 3D buildings package' : 'Build vector tiles'}
        </button>
        {feedback && <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>}
      </div>
      <p className="studio-panel__note">
        Builds keep running on the server even if you close this or the server restarts.
        {form.format === '3dbuildings'
          ? <> The finished package shows up under <b>3D buildings packages</b> below, and in Admin → Offline Maps&apos; "3D buildings" layer.</>
          : <> Enable <b>3D Buildings</b> in the Layers panel once a build finishes.</>}
      </p>

      {/* ---- Builds ---- */}
      <div className="studio-panel__sec">
        Builds · {jobs.length}
        {agent && (
          <span className="studio-panel__dim" style={{ marginLeft: 8, fontWeight: 400 }} title="mapbuilder sidecar">
            · agent {agent.online ? 'online' : 'offline'}
            {agent.ageSeconds != null ? ` · last contact ${Math.round(agent.ageSeconds)}s ago` : ' · no contact'}
          </span>
        )}
      </div>
      {jobs.length === 0 && <div className="studio-panel__note">No builds yet.</div>}
      {jobs.map((j) => {
        const live = j.state === 'running' || j.state === 'queued';
        const when = ago(j.at);
        const is3d = j.format === '3dbuildings';
        return (
          <div key={j.id} className="studio-panel__row" onContextMenu={(e) => rowMenu(e, 'build', j)}>
            <span className={`chip ${STATE_CHIP[j.state] || 'chip--off'}`}>
              {live && <span className="studio-spin" aria-hidden="true" />}
              {!live && <span className="chip__dot" />}
              {(j.state || 'unknown').toUpperCase()}
            </span>
            <span
              className={`chip ${is3d ? 'chip--blue' : 'chip--brand'}`}
              title={is3d ? '3D buildings — a downloadable package, not streamed' : 'Vector tiles — streamed live, not a downloadable offline map'}
            >
              {is3d ? '3D BUILDINGS' : 'VECTOR'}
            </span>
            <span className="data-table__mono">{j.name}</span>
            <span className="studio-panel__dim" style={{ flexBasis: '100%' }}>
              {j.detail || j.area || j.bounds || ''}{when ? ` · ${when}` : ''}
            </span>
            <span style={{ flex: 1 }} />
            <button type="button" className="btn btn--ghost btn--sm" title="Cancel / remove" onClick={() => { cancelMapBuild(j.id).then(load); }}>✕</button>
          </div>
        );
      })}

      {/* ---- Streaming packages ---- */}
      <div className="studio-panel__sec">Vector packages (streamed) · {packages.length}</div>
      {packages.length === 0 && <div className="studio-panel__note">No vector packages yet.</div>}
      {packages.map((p) => (
        <div key={p.name} className="studio-panel__row" onContextMenu={(e) => rowMenu(e, 'package', p)}>
          <span className="chip chip--brand" title="Vector tiles — streamed live, not a downloadable offline map">VECTOR</span>
          <span className="data-table__mono">{p.name}</span>
          <span className="studio-panel__dim">{fmtBytes(p.sizeBytes)}</span>
          <span style={{ flex: 1 }} />
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => showQr(p.name)}>Show QR</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={async () => {
            if (await confirm(`Delete package "${p.name}"?`)) deleteMapPackage(p.name).then(load);
          }}>Delete</button>
        </div>
      ))}

      {/* ---- 3D buildings packages ---- */}
      <div className="studio-panel__sec">3D buildings packages · {packages3d.length}</div>
      {packages3d.length === 0 && <div className="studio-panel__note">No 3D-buildings packages yet.</div>}
      {packages3d.map((p) => (
        <div key={p.name} className="studio-panel__row">
          <span className="chip chip--blue" title="3D buildings — a downloadable package, not streamed">3D BUILDINGS</span>
          <span className="data-table__mono">{p.name}</span>
          <span className="studio-panel__dim">{fmtBytes(p.sizeBytes)}</span>
          <span style={{ flex: 1 }} />
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => downloadMapPackage3d(p.name)}>Download</button>
        </div>
      ))}
      <p className="studio-panel__note">
        Use a 3D-buildings package from Admin → Offline Maps&apos; "3D buildings" layer to bundle it into an
        ATAK data package, or <b>Add to mission</b> from Admin → Map Studio.
      </p>

      {/* ---- Tile sources ---- */}
      <div className="studio-panel__sec">Tile sources · {sources.length}</div>
      {sources.map((s) => (
        <div key={s.id} className="studio-panel__row">
          <span className="data-table__mono">{s.id}</span>
          <span className="studio-panel__dim">{s.label}</span>
        </div>
      ))}

      {menu && (
        <div className="map-menu" style={{ position: 'fixed', left: menu.x, top: menu.y, zIndex: 60 }}>
          <div className="map-menu__head">{menu.item.name}</div>
          {menu.kind === 'package' && (
            <>
              <button type="button" className="map-menu__item" onClick={() => { showQr(menu.item.name); setMenu(null); }}>Show ATAK QR (3D)</button>
              <button type="button" className="map-menu__item" onClick={() => { navigator.clipboard?.writeText(tilesUrl(menu.item.name)); setMenu(null); }}>Copy tiles URL</button>
              <button type="button" className="map-menu__item" onClick={async () => {
                if (await confirm(`Delete package "${menu.item.name}"?`)) deleteMapPackage(menu.item.name).then(load);
                setMenu(null);
              }}>Delete package</button>
            </>
          )}
          {menu.kind === 'build' && (
            <>
              <button type="button" className="map-menu__item" onClick={() => { setLogFor(menu.item.id); setMenu(null); }}>View logs</button>
              {menu.item.detail && <button type="button" className="map-menu__item" onClick={() => { navigator.clipboard?.writeText(String(menu.item.detail)); setMenu(null); }}>Copy status detail</button>}
              <button type="button" className="map-menu__item" onClick={() => { cancelMapBuild(menu.item.id).then(load); setMenu(null); }}>
                {menu.item.state === 'running' || menu.item.state === 'queued' ? 'Cancel build' : 'Remove'}
              </button>
            </>
          )}
        </div>
      )}

      {logFor && (
        <div
          role="dialog"
          aria-modal="true"
          style={{ position: 'fixed', inset: '8% 6%', zIndex: 70, display: 'flex', flexDirection: 'column',
            background: 'var(--panel, #0d1117)', border: '1px solid var(--border, #30363d)', borderRadius: 8, padding: 12 }}
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: 8, marginBottom: 8 }}>
            <strong className="data-table__mono">{jobs.find((j) => j.id === logFor)?.name || logFor}</strong>
            <span className="studio-panel__dim">build log · newest first</span>
            <span style={{ flex: 1 }} />
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setLogFor(null)}>Close</button>
          </div>
          <pre style={{ flex: 1, overflow: 'auto', margin: 0, fontSize: 12, lineHeight: 1.4, whiteSpace: 'pre-wrap', wordBreak: 'break-word' }}>
            {logText ? logText.split('\n').reverse().join('\n') : '…'}
          </pre>
        </div>
      )}

      {qr && (
        <div
          role="dialog"
          aria-modal="true"
          onClick={() => setQr(null)}
          style={{ position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.6)', zIndex: 70, display: 'flex', alignItems: 'center', justifyContent: 'center', padding: 16 }}
        >
          <div
            onClick={(e) => e.stopPropagation()}
            style={{ background: '#12161c', border: '1px solid var(--border-panel, #2a3340)', borderRadius: 8, padding: 18, maxWidth: 320, display: 'flex', flexDirection: 'column', alignItems: 'center', gap: 12 }}
          >
            <div style={{ alignSelf: 'stretch', display: 'flex', justifyContent: 'space-between', alignItems: 'baseline', gap: 8 }}>
              <b>ATAK 3D · <span className="data-table__mono">{qr.name}</span></b>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setQr(null)}>Close</button>
            </div>
            <div style={{ background: '#fff', padding: 10, borderRadius: 8, lineHeight: 0 }}>
              <QRCodeSVG value={qr.link} size={200} level="M" marginSize={1} />
            </div>
            <div className="studio-panel__note" style={{ textAlign: 'center', margin: 0 }}>
              Scan in ATAK (or the device camera) to stream these buildings as 3D vector — link also copied to the clipboard.
            </div>
            <div className="data-table__mono" style={{ fontSize: 10, opacity: 0.5, wordBreak: 'break-all', textAlign: 'center' }}>{qr.descriptor}</div>
          </div>
        </div>
      )}
    </div>
  );
}
