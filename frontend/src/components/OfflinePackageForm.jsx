// Shared "build an offline package" form — the layer toggles (tiles / DTED /
// 3D buildings / image overlays), RBAC group scope, and ATAK delivery choice.
// Used both by Admin → Offline Maps (manual lat/lon bbox) and the operator
// map's "Download new area" / "Save terrain offline" popup (a drawn box) —
// previously two independent re-implementations of the same fields.
//   POST /api/offlinemaps/compose[/estimate]
//   POST /api/mapstudio/jobs            (inline "generate a buildings package")
//   GET  /api/mapstudio/jobs            (poll the generate job)
//   GET  /api/mapstudio/packages3d      (refresh once it's done)

import { useEffect, useRef, useState } from 'react';
import { Field, SelectField, CheckField } from './Field.jsx';
import {
  getOfflineMaps, estimateOfflinePackage, composeOfflinePackage,
  getMissions, getMapPackages3d, getImageOverlays, getTeams,
  createMapBuild, getMapBuilds,
} from '../api.js';

const DTED_LEVELS = [
  { value: '0', label: 'DTED0 — ~1 km posts' },
  { value: '1', label: 'DTED1 — ~100 m posts' },
  { value: '2', label: 'DTED2 — ~30 m posts' },
];

const GENERATE_VALUE = '__generate__';

// A handful of common Geofabrik regions as presets; any valid Geofabrik path
// (e.g. "europe/netherlands") also works typed into the field. "planet" is the
// EXPLICIT whole-world source (~90GB download + a long build) — deliberately a
// typed/selected choice so a bounds box never pulls it by accident. Shared with
// Map Studio's own "Generate map" form (MapStudio.jsx) — one preset list.
export const REGION_PRESETS = [
  '', 'monaco', 'netherlands', 'belgium', 'great-britain', 'ireland-and-northern-ireland',
  'france', 'germany', 'switzerland', 'us/california', 'us/new-york', 'planet',
];

export const mb = (bytes) => (bytes > 0 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : bytes === 0 ? '0 B' : '—');

/** Multi-select team/group picker (checkbox list). Empty = public. */
export function GroupPicker({ groups, selected, onToggle }) {
  if (groups.length === 0) return null;
  return (
    <div className="field">
      <span className="field__label">Groups (RBAC scope)</span>
      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 4 }}>
        {groups.map((g) => (
          <label key={g.name} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, cursor: 'pointer' }}>
            <input type="checkbox" checked={selected.includes(g.name)} onChange={() => onToggle(g.name)} />
            {g.name}
          </label>
        ))}
      </div>
      <span className="panel__note" style={{ paddingTop: 4 }}>
        {selected.length === 0 ? 'Public — visible to every device.' : `Visible to: ${selected.join(', ')}`}
      </span>
    </div>
  );
}

// One layer block: a toggle plus its controls (shown indented when enabled).
function Layer({ on, onToggle, label, hint, disabled, disabledNote, children }) {
  return (
    <div className="field" style={{ opacity: disabled ? 0.55 : 1 }}>
      <CheckField label={label} checked={on && !disabled} onChange={disabled ? () => {} : onToggle} />
      {hint && <span className="panel__note" style={{ marginTop: 2 }}>{disabled ? disabledNote || hint : hint}</span>}
      {on && !disabled && (
        <div style={{ paddingLeft: 24, paddingTop: 6, display: 'flex', flexDirection: 'column', gap: 8 }}>{children}</div>
      )}
    </div>
  );
}

/**
 * bbox: {minLat,minLon,maxLat,maxLon} (numbers) — pass null while the caller's
 *   own area entry (manual fields or a map drag) isn't resolved to a box yet.
 * bboxFields: optional ReactNode rendered between Name and Layers — the
 *   admin page's manual lat/lon inputs. The map popup already shows its drawn
 *   box elsewhere and leaves this unset.
 * autoEstimate: recompute the estimate on every field change instead of
 *   showing a manual "Estimate" button (the map popup's behaviour).
 * onCancel: render a Cancel button next to Submit (the map popup's behaviour).
 */
export default function OfflinePackageForm({
  bbox, bboxFields, submitLabel = 'Build Package', autoEstimate = false,
  defaultSource = 'osm', initialName, onQueued, onCancel,
}) {
  const [name, setName] = useState(initialName || '');
  const [sources, setSources] = useState([]);
  const [tilesOn, setTilesOn] = useState(true);
  const [source, setSource] = useState(defaultSource);
  const [minZoom, setMinZoom] = useState('10');
  const [maxZoom, setMaxZoom] = useState('14');
  const [dtedOn, setDtedOn] = useState(false);
  const [dtedLevel, setDtedLevel] = useState('1');
  const [buildingsOn, setBuildingsOn] = useState(false);
  const [buildingsPkg, setBuildingsPkg] = useState('');
  const [buildingPkgs, setBuildingPkgs] = useState([]);
  const [overlaysOn, setOverlaysOn] = useState(false);
  const [overlayIds, setOverlayIds] = useState([]);
  const [overlays, setOverlays] = useState([]);
  const [groups, setGroups] = useState([]);
  const [selGroups, setSelGroups] = useState([]);
  const [missions, setMissions] = useState([]);
  const [delivery, setDelivery] = useState('none');
  const [mission, setMission] = useState('');
  const [estimate, setEstimate] = useState(null);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);

  // Inline "generate a new 3D-buildings package" — kills the old dead end
  // ("None (build one in Map Studio)") by running the Map Studio build right
  // here, over the same area, without leaving the page.
  const [genOpen, setGenOpen] = useState(false);
  const [genName, setGenName] = useState('');
  const [genRegion, setGenRegion] = useState('');
  const [genScoped, setGenScoped] = useState(true); // clip the build to this area's box
  const [genBusy, setGenBusy] = useState(false);
  const [genStatus, setGenStatus] = useState(null); // { ok, msg } | null
  const genPollRef = useRef(null);

  // The admin page's "Make ATAK map" deep-link (from Map Studio / Elevation)
  // sets this after mount, once its own bbox fields are prefilled.
  useEffect(() => {
    if (initialName) setName(initialName);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [initialName]);

  useEffect(() => {
    getOfflineMaps().then((r) => { if (r?.sources) setSources(r.sources); });
    getMapPackages3d().then((p) => { if (Array.isArray(p)) setBuildingPkgs(p); });
    getImageOverlays().then((o) => { if (Array.isArray(o)) setOverlays(o); });
    getTeams().then((t) => { if (Array.isArray(t)) setGroups(t); });
    getMissions().then((m) => { if (Array.isArray(m)) setMissions(m); });
    return () => clearInterval(genPollRef.current);
  }, []);

  const toggleOverlay = (id) =>
    setOverlayIds((xs) => (xs.includes(id) ? xs.filter((x) => x !== id) : [...xs, id]));
  const toggleGroup = (g) =>
    setSelGroups((xs) => (xs.includes(g) ? xs.filter((x) => x !== g) : [...xs, g]));

  const bboxValid = !!bbox && Number.isFinite(bbox.minLat) && Number.isFinite(bbox.minLon)
    && Number.isFinite(bbox.maxLat) && Number.isFinite(bbox.maxLon)
    && bbox.minLat < bbox.maxLat && bbox.minLon < bbox.maxLon;
  const anyLayer = tilesOn || dtedOn || (buildingsOn && buildingsPkg) || (overlaysOn && overlayIds.length > 0);

  const body = () => {
    const b = {
      name: name.trim(),
      minLat: bbox.minLat, minLon: bbox.minLon, maxLat: bbox.maxLat, maxLon: bbox.maxLon,
      delivery, groups: selGroups,
    };
    if (delivery === 'mission') b.mission = mission || undefined;
    if (tilesOn) b.tiles = { source, minZoom: Number(minZoom), maxZoom: Number(maxZoom) };
    if (dtedOn) b.dtedLevel = Number(dtedLevel);
    if (buildingsOn && buildingsPkg) b.buildingsPackage = buildingsPkg;
    if (overlaysOn && overlayIds.length) b.overlayIds = overlayIds;
    return b;
  };

  const runEstimate = async () => {
    if (!bboxValid || !anyLayer) { setEstimate(null); return; }
    const res = await estimateOfflinePackage({ ...body(), name: name.trim() || 'estimate' });
    setEstimate(res.ok ? res.body : null);
  };

  useEffect(() => {
    if (!autoEstimate) return;
    runEstimate();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [autoEstimate, bbox, tilesOn, source, minZoom, maxZoom, dtedOn, dtedLevel, buildingsOn, buildingsPkg, overlaysOn, overlayIds, selGroups, delivery, mission]);

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await composeOfflinePackage(body());
    setBusy(false);
    if (res.ok) {
      onQueued?.(res.body);
      setName('');
      setTilesOn(true); setDtedOn(false); setBuildingsOn(false); setBuildingsPkg('');
      setOverlaysOn(false); setOverlayIds([]); setSelGroups([]); setDelivery('none'); setMission('');
      setEstimate(null);
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const startGenerate = async () => {
    if (!genName.trim() || !genRegion.trim()) {
      setGenStatus({ ok: false, msg: 'Name and a Geofabrik region are both required.' });
      return;
    }
    setGenBusy(true);
    setGenStatus(null);
    const req = {
      name: genName.trim(),
      area: genRegion.trim(),
      minZoom: 13, maxZoom: 14,
      format: '3dbuildings',
    };
    if (genScoped && bboxValid) req.bounds = `${bbox.minLon},${bbox.minLat},${bbox.maxLon},${bbox.maxLat}`;
    const res = await createMapBuild(req);
    if (!res.ok) {
      setGenBusy(false);
      setGenStatus({ ok: false, msg: res.body?.error || 'Could not start the build.' });
      return;
    }
    setGenStatus({ ok: true, msg: `Building "${res.body.name}"… this can take a few minutes.` });
    clearInterval(genPollRef.current);
    genPollRef.current = setInterval(async () => {
      const jobs = await getMapBuilds();
      const job = Array.isArray(jobs) ? jobs.find((j) => j.id === res.body.id) : null;
      if (!job || job.state === 'running' || job.state === 'queued') return;
      clearInterval(genPollRef.current);
      setGenBusy(false);
      if (job.state === 'done') {
        const pkgs = await getMapPackages3d();
        if (Array.isArray(pkgs)) setBuildingPkgs(pkgs);
        setBuildingsPkg(res.body.name);
        setGenOpen(false);
        setGenName(''); setGenRegion('');
        setGenStatus(null);
      } else {
        setGenStatus({ ok: false, msg: `Build failed — see Admin → Map Studio for the log.` });
      }
    }, 3000);
  };

  return (
    <form className="form" onSubmit={submit}>
      <Field label="Name" value={name} onChange={setName} placeholder="AO name" autoFocus maxLength={64} required />

      {bboxFields}

      <div className="field">
        <span className="field__label">Layers to include</span>
      </div>

      <Layer on={tilesOn} onToggle={() => setTilesOn((v) => !v)} label="Base map tiles" hint="Raster imagery (MBTiles) for the area.">
        <SelectField
          label="Map source"
          value={source}
          onChange={setSource}
          options={sources.length
            ? sources.map((s) => ({ value: s.id, label: `${s.label} (max z${s.maxZoom})` }))
            : [{ value: 'osm', label: 'OpenStreetMap' }]}
        />
        <Field label="Min zoom" value={minZoom} onChange={setMinZoom} placeholder="10" />
        <Field label="Max zoom" value={maxZoom} onChange={setMaxZoom} placeholder="14" />
      </Layer>

      <Layer on={dtedOn} onToggle={() => setDtedOn((v) => !v)} label="DTED elevation" hint="Copernicus GLO-30 → DTED, for terrain/LOS in ATAK.">
        <SelectField label="DTED level" value={dtedLevel} onChange={setDtedLevel} options={DTED_LEVELS} />
      </Layer>

      <Layer
        on={buildingsOn}
        onToggle={() => setBuildingsOn((v) => !v)}
        label="3D buildings"
        hint="Bundle a 3D-buildings package as a ground overlay — extruded building footprints that layer on top of the base map in ATAK, not a standalone map of their own."
      >
        <SelectField
          label="Buildings package"
          value={genOpen ? GENERATE_VALUE : buildingsPkg}
          onChange={(v) => {
            if (v === GENERATE_VALUE) { setGenOpen(true); setGenStatus(null); return; }
            setGenOpen(false);
            setBuildingsPkg(v);
          }}
          options={[
            { value: '', label: '— select a package —' },
            { value: GENERATE_VALUE, label: '+ Generate new…' },
            ...buildingPkgs.map((p) => ({ value: p.name, label: `${p.name} (${mb(p.sizeBytes)})` })),
          ]}
        />
        {genOpen && (
          <div style={{ border: '1px solid var(--border)', borderRadius: 6, padding: 10, display: 'flex', flexDirection: 'column', gap: 8 }}>
            <Field label="New package name" value={genName} onChange={setGenName} placeholder="ao-buildings" disabled={genBusy} />
            <label className="field">
              <span className="field__label">Region (Geofabrik) — the data source</span>
              <input
                className="field__input"
                list="offline-pkg-regions"
                value={genRegion}
                onChange={(e) => setGenRegion(e.target.value)}
                placeholder="netherlands, germany, europe/netherlands…"
                disabled={genBusy}
              />
              <datalist id="offline-pkg-regions">
                {REGION_PRESETS.filter(Boolean).map((r) => <option key={r} value={r} />)}
              </datalist>
            </label>
            {bboxValid && (
              <CheckField
                label="Scope to this area's box"
                checked={genScoped}
                onChange={setGenScoped}
              />
            )}
            <span className="panel__note" style={{ margin: 0 }}>
              {bboxValid
                ? (genScoped ? "Clipped to this area's box — only buildings inside it are extruded." : 'Building the WHOLE region — large regions take minutes and a lot of disk.')
                : 'Needs a Geofabrik region as the data source; large regions take minutes.'}
            </span>
            <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
              <button type="button" className="btn btn--sm" disabled={genBusy} onClick={startGenerate}>
                {genBusy ? 'Building…' : 'Generate'}
              </button>
              <button type="button" className="btn btn--ghost btn--sm" disabled={genBusy} onClick={() => { setGenOpen(false); setGenStatus(null); }}>
                Cancel
              </button>
            </div>
            {genStatus && (
              <span className={`form-feedback ${genStatus.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{genStatus.msg}</span>
            )}
          </div>
        )}
      </Layer>

      <Layer
        on={overlaysOn}
        onToggle={() => setOverlaysOn((v) => !v)}
        label="Image overlays"
        hint="Imported KMZ GroundOverlays (GRGs) bundled as KMZ in the package."
        disabled={overlays.length === 0}
        disabledNote="No image overlays imported yet."
      >
        <div style={{ display: 'flex', flexDirection: 'column', gap: 5 }}>
          {overlays.map((o) => (
            <label key={o.id} style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer' }}>
              <input type="checkbox" checked={overlayIds.includes(o.id)} onChange={() => toggleOverlay(o.id)} />
              {o.name}
            </label>
          ))}
        </div>
      </Layer>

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

      <GroupPicker groups={groups} selected={selGroups} onToggle={toggleGroup} />

      <div className="form-actions">
        {!autoEstimate && (
          <button type="button" className="btn btn--ghost" onClick={runEstimate} disabled={!bboxValid || !anyLayer}>
            Estimate
          </button>
        )}
        <button className="btn" type="submit" disabled={busy || !name.trim() || !bboxValid || !anyLayer}>
          {busy ? 'Queuing…' : submitLabel}
        </button>
        {onCancel && (
          <button type="button" className="btn btn--ghost" onClick={onCancel}>
            Cancel
          </button>
        )}
        {estimate && (
          <span className={`form-feedback ${estimate.tiles > estimate.maxTiles || estimate.dtedTiles > estimate.maxDted ? 'form-feedback--error' : 'form-feedback--ok'}`}>
            {tilesOn && `≈ ${estimate.tiles.toLocaleString()} tiles, ~${Math.max(1, Math.round(estimate.approxMb))} MB`}
            {tilesOn && estimate.dtedTiles > 0 && ' · '}
            {estimate.dtedTiles > 0 && `${estimate.dtedTiles} DTED tile${estimate.dtedTiles === 1 ? '' : 's'}`}
            {estimate.tiles > estimate.maxTiles ? ' — over the tile cap, shrink the area or zoom' : ''}
            {estimate.dtedTiles > estimate.maxDted ? ` — over the ${estimate.maxDted}-DTED-tile cap, shrink the area` : ''}
          </span>
        )}
        {feedback && (
          <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>
        )}
      </div>
    </form>
  );
}
