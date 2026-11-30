// Roster TOOLS tab: compact right-sidebar surface for the operator map tools
// that otherwise live only on the left rail.
//   · Focus Area — the ingest-gate plugin's live status (same settings the
//     ◎ FocusAreaTool reads), with a plugin on/off toggle (admin), per-area
//     go-to, "Draw on map" (arms the rail tool via a window event) and Clear.
//   · Elevation packages — active/recent DTED jobs (polls the same
//     /api/elevation/jobs the ⛰ ElevationTool uses) rendered as roster rows
//     with live progress bars; "New package" arms the rail tool's box draw;
//     admin-gated exactly like the rail button.

import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import {
  getPlugins,
  getPluginSettings,
  savePluginSettings,
  togglePlugin,
  getElevationJobs,
  cancelElevationJob,
  deleteElevationJob,
  deleteElevationJobPackage,
  publishElevationJobPackage,
  addElevationJobToPackage,
  clearElevationCache,
  addElevationJobToMission,
  getMissions,
  getDataPackages,
  getMe,
} from '../api.js';
import { parseAreas, removeAreaLine, renameAreaLine, notifyFocusChanged } from './FocusAreaTool.jsx';

const CYAN = '#22d3ee';
const TEAL = '#35c3b0';
const RED = '#ef4444';
const DIM = '#64748b';

/** Small status pill, roster-chip style. */
function Chip({ color, children }) {
  return (
    <span style={{
      display: 'inline-block', padding: '1px 8px', borderRadius: 999,
      border: `1px solid ${color}`, color, fontSize: 10, fontWeight: 700,
      letterSpacing: '.08em', textTransform: 'uppercase', whiteSpace: 'nowrap',
    }}>
      {children}
    </span>
  );
}

/** Thin progress bar for running elevation jobs. */
function Progress({ done, total }) {
  const pct = total > 0 ? Math.min(100, Math.round((done / total) * 100)) : 0;
  return (
    <div style={{ height: 3, borderRadius: 2, background: 'rgba(255,255,255,.08)', overflow: 'hidden' }}>
      <div style={{ height: '100%', width: `${pct}%`, background: CYAN, transition: 'width .4s' }} />
    </div>
  );
}

export default function RosterTools({ onShowPackages, onGoTo }) {
  const [isAdmin, setIsAdmin] = useState(false);

  // --- focus area status (mirrors FocusAreaTool.refresh) -------------------
  const [focusAvailable, setFocusAvailable] = useState(true);
  const [focusEnabled, setFocusEnabled] = useState(false);
  const [areas, setAreas] = useState([]);
  const [focusBusy, setFocusBusy] = useState(false);
  const [focusMsg, setFocusMsg] = useState(null);

  // --- elevation jobs -------------------------------------------------------
  const [jobs, setJobs] = useState(null); // null = loading / not allowed
  const [cacheBytes, setCacheBytes] = useState(0);
  const [elevMsg, setElevMsg] = useState(null);
  const pollRef = useRef(null);

  // Right-click menu for focus-area + elevation-job rows: { x, y, kind, item, index }.
  const [rowMenu, setRowMenu] = useState(null);
  useEffect(() => {
    if (!rowMenu) return undefined;
    const openedAt = Date.now();
    const close = (e) => {
      if (Date.now() - openedAt < 50) return; // ignore the opening gesture (Mac ctrl-click)
      if (e.type === 'click' && e.target.closest?.('.map-menu')) return;
      setRowMenu(null);
    };
    window.addEventListener('click', close);
    window.addEventListener('scroll', close, true);
    return () => { window.removeEventListener('click', close); window.removeEventListener('scroll', close, true); };
  }, [rowMenu]);

  const refreshFocus = async () => {
    const [settings, plugins] = await Promise.all([getPluginSettings('focus-area'), getPlugins()]);
    setFocusAvailable(settings != null);
    if (settings) setAreas(parseAreas(settings.values?.areas));
    const row = Array.isArray(plugins) ? plugins.find((p) => p.id === 'focus-area') : null;
    if (row) setFocusEnabled(row.enabled === true && row.removed !== true);
  };

  const refreshJobs = async () => {
    const r = await getElevationJobs();
    if (r) {
      setJobs((prev) => {
        // A job that newly reached 'done' with a package just published it —
        // tell the Packages views to refresh so it shows up without a reload.
        const pending = new Set((prev ?? []).filter((j) => j.status !== 'done').map((j) => j.id));
        if (r.jobs.some((j) => j.status === 'done' && j.packageId && pending.has(j.id))) {
          window.dispatchEvent(new CustomEvent('fttak:packages-changed'));
        }
        return r.jobs;
      });
      setCacheBytes(r.cacheBytes ?? 0);
    }
  };

  useEffect(() => {
    getMe().then((who) => setIsAdmin(who?.role === 'administrator'));
    refreshFocus();
    // Stay in sync with the ◎ map tool: when an area is added by drawing (or
    // removed/renamed anywhere), this list re-fetches instead of going stale.
    const onChanged = () => refreshFocus();
    window.addEventListener('fttak:focus-changed', onChanged);
    return () => window.removeEventListener('fttak:focus-changed', onChanged);
  }, []);

  // Jobs: load when admin, poll while anything runs (tab unmounts on switch).
  // Also re-fetch whenever the ⛰ ElevationTool (armed from here via the "New
  // package" button, a different component) creates or changes a job — without
  // this, a freshly-queued build never enters our list and the poll never
  // starts, so the row stays stale until a tab switch remounts us.
  useEffect(() => {
    if (!isAdmin) return undefined;
    refreshJobs();
    const onChanged = () => refreshJobs();
    window.addEventListener('fttak:elevation-changed', onChanged);
    return () => {
      window.removeEventListener('fttak:elevation-changed', onChanged);
      clearInterval(pollRef.current);
    };
  }, [isAdmin]);

  useEffect(() => {
    clearInterval(pollRef.current);
    if (isAdmin && (jobs ?? []).some((j) => j.status === 'queued' || j.status === 'running')) {
      pollRef.current = setInterval(refreshJobs, 4000);
    }
    return () => clearInterval(pollRef.current);
  }, [isAdmin, jobs]);

  const gateLive = focusEnabled && areas.length > 0;

  // Remove one focus area (read-modify-write on the fresh areas text; the
  // same helper the ◎ tool's panel uses). Removing the last = gate off.
  const removeFocusArea = async (index) => {
    setFocusBusy(true);
    setFocusMsg(null);
    const fresh = await getPluginSettings('focus-area');
    if (fresh?.values?.areas == null) {
      // Failed fetch must abort — rewriting from nothing would wipe every
      // area and silently turn the ingest gate off.
      setFocusBusy(false);
      setFocusMsg({ ok: false, msg: 'Could not load current areas — nothing changed. Try again.' });
      return;
    }
    const next = removeAreaLine(fresh.values.areas, index);
    const res = await savePluginSettings('focus-area', { areas: next });
    setFocusBusy(false);
    if (res.ok) {
      setFocusMsg({ ok: true, msg: next.trim() ? 'Area removed.' : 'Last area removed — gate off.' });
      notifyFocusChanged();
    } else {
      setFocusMsg({
        ok: false,
        msg: res.status === 403 ? 'Remove failed — admin role required.' : res.body?.error || 'Remove failed.',
      });
    }
  };

  // Rename one focus area (its trailing `# name` label; empty clears it).
  const renameFocusArea = async (index, a) => {
    // eslint-disable-next-line no-alert
    const name = window.prompt('Area name (empty clears it):', a.name || '');
    if (name == null) return;
    setFocusBusy(true);
    setFocusMsg(null);
    const fresh = await getPluginSettings('focus-area');
    if (fresh?.values?.areas == null) {
      setFocusBusy(false);
      setFocusMsg({ ok: false, msg: 'Could not load current areas — nothing changed. Try again.' });
      return;
    }
    const next = renameAreaLine(fresh.values.areas, index, name);
    const res = await savePluginSettings('focus-area', { areas: next });
    setFocusBusy(false);
    if (res.ok) {
      setFocusMsg({ ok: true, msg: name.trim() ? 'Area renamed.' : 'Area name cleared.' });
      notifyFocusChanged();
    } else {
      setFocusMsg({
        ok: false,
        msg: res.status === 403 ? 'Rename failed — admin role required.' : res.body?.error || 'Rename failed.',
      });
    }
  };

  const clearFocus = async () => {
    // eslint-disable-next-line no-alert
    if (!window.confirm('Clear ALL focus areas? The ingest gate turns off and all traffic flows again.')) return;
    setFocusBusy(true);
    setFocusMsg(null);
    const res = await savePluginSettings('focus-area', { areas: '' });
    setFocusBusy(false);
    if (res.ok) {
      setFocusMsg({ ok: true, msg: 'Focus area cleared — gate off.' });
      notifyFocusChanged();
    } else {
      setFocusMsg({
        ok: false,
        msg: res.status === 403 ? 'Clear failed — admin role required.' : res.body?.error || 'Clear failed.',
      });
    }
  };

  const toggleFocusPlugin = async () => {
    setFocusBusy(true);
    setFocusMsg(null);
    const res = await togglePlugin('focus-area');
    setFocusBusy(false);
    if (res.ok) notifyFocusChanged();
    else {
      setFocusMsg({
        ok: false,
        msg: res.status === 403 ? 'Toggle failed — admin role required.' : res.body?.error || 'Toggle failed.',
      });
    }
  };

  // Fly-to bounds for a focus area: the bbox itself, or the circle's
  // enclosing box (1° lat ≈ 111.32 km; lon shrinks by cos(lat)).
  const areaBounds = (a) => {
    if (a.kind !== 'circle') return { bounds: [[a.west, a.south], [a.east, a.north]] };
    const dLat = a.radiusKm / 111.32;
    const dLon = a.radiusKm / (111.32 * Math.max(0.1, Math.cos((a.lat * Math.PI) / 180)));
    return { bounds: [[a.lon - dLon, a.lat - dLat], [a.lon + dLon, a.lat + dLat]] };
  };

  const recent = (jobs ?? []).slice(0, 6);
  const running = recent.filter((j) => j.status === 'running' || j.status === 'queued').length;

  const statusChip = (j) =>
    j.status === 'done' ? <Chip color={TEAL}>done</Chip>
      : j.status === 'failed' ? <Chip color={RED}>failed</Chip>
        : j.status === 'canceled' ? <Chip color={DIM}>canceled</Chip>
          : j.status === 'queued' ? <Chip color={DIM}>queued</Chip>
            : <Chip color={CYAN}>running</Chip>;

  const mb = (b) => `${(b / 1024 / 1024).toFixed(b >= 100 * 1024 * 1024 ? 0 : 1)} MB`;

  const removeJob = async (j) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Remove elevation job ${j.name}? Cached tiles stay${j.packageId ? '; its data package stays too (delete it separately)' : ''}.`)) return;
    setElevMsg(null);
    const res = await deleteElevationJob(j.id);
    if (!res.ok) setElevMsg({ ok: false, msg: res.body?.error || 'Remove failed.' });
    refreshJobs();
  };

  const removePackage = async (j) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Delete the data package produced by ${j.name}? Devices stop receiving it.`)) return;
    setElevMsg(null);
    const res = await deleteElevationJobPackage(j.id);
    setElevMsg(res.ok
      ? { ok: true, msg: 'Package deleted.' }
      : { ok: false, msg: res.body?.error || 'Package delete failed.' });
    refreshJobs();
  };

  const notifyChanged = () => {
    window.dispatchEvent(new CustomEvent('fttak:packages-changed'));
    window.dispatchEvent(new CustomEvent('fttak:elevation-changed'));
  };

  // The build produces the DTED data only; this creates a brand-new data package
  // from it on demand (build-then-publish, like Map Studio / offline maps).
  const publishJob = async (j) => {
    setElevMsg({ ok: true, msg: `Creating a data package from "${j.name}"…` });
    const res = await publishElevationJobPackage(j.id);
    setElevMsg(res.ok
      ? { ok: true, msg: `Created "${res.body?.package?.name ?? j.name}" — see Data Packages.` }
      : { ok: false, msg: res.body?.error || 'Create failed.' });
    refreshJobs();
    if (res.ok) notifyChanged();
  };

  const clearCache = async () => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Clear ${mb(cacheBytes)} of cached DEM/DTED tiles? Future packages re-download what they need.`)) return;
    setElevMsg(null);
    const res = await clearElevationCache();
    setElevMsg(res.ok
      ? { ok: true, msg: `Cache cleared — ${mb(res.body?.freedBytes ?? 0)} freed.` }
      : { ok: false, msg: res.body?.error || 'Cache clear failed.' });
    refreshJobs();
  };

  // --- inline pickers: add to an existing package / attach to a mission ------
  // Only one is open at a time; both anchor under the job row they belong to.
  const [missionPickFor, setMissionPickFor] = useState(null); // job id | null
  const [missionList, setMissionList] = useState(null);
  const [missionSel, setMissionSel] = useState('');
  const [pkgPickFor, setPkgPickFor] = useState(null); // job id | null
  const [pkgList, setPkgList] = useState(null);
  const [pkgSel, setPkgSel] = useState('');

  const openMissionPick = async (j) => {
    setElevMsg(null);
    setPkgPickFor(null);
    if (missionPickFor === j.id) {
      setMissionPickFor(null);
      return;
    }
    setMissionPickFor(j.id);
    setMissionList(null);
    const list = await getMissions();
    setMissionList(Array.isArray(list) ? list : []);
    setMissionSel(Array.isArray(list) && list.length > 0 ? list[0].name : '');
  };

  // Attach works on ANY finished job: if it has no package yet, mint one first
  // (the mission attach resolves the job's package server-side), then attach.
  const attachToMission = async (j) => {
    if (!missionSel) return;
    if (!j.packageId) {
      setElevMsg({ ok: true, msg: `Packaging "${j.name}" before attaching…` });
      const pub = await publishElevationJobPackage(j.id);
      if (!pub.ok) {
        setElevMsg({ ok: false, msg: pub.body?.error || 'Could not create the package to attach.' });
        return;
      }
    }
    const res = await addElevationJobToMission(j.id, missionSel);
    setElevMsg(res.ok
      ? { ok: true, msg: `Attached to mission ${res.body?.mission ?? missionSel} — subscribed devices sync it.` }
      : { ok: false, msg: res.body?.error || 'Attach failed.' });
    if (res.ok) {
      setMissionPickFor(null);
      refreshJobs();
      notifyChanged();
    }
  };

  const openPkgPick = async (j) => {
    setElevMsg(null);
    setMissionPickFor(null);
    if (pkgPickFor === j.id) {
      setPkgPickFor(null);
      return;
    }
    setPkgPickFor(j.id);
    setPkgList(null);
    const list = await getDataPackages();
    const rows = Array.isArray(list) ? list.filter((p) => p.hash) : [];
    setPkgList(rows);
    setPkgSel(rows.length > 0 ? rows[0].id : '');
  };

  const addToExistingPackage = async (j) => {
    if (!pkgSel) return;
    setElevMsg({ ok: true, msg: `Adding "${j.name}" to the data package…` });
    const res = await addElevationJobToPackage(j.id, pkgSel);
    setElevMsg(res.ok
      ? { ok: true, msg: `Added to "${res.body?.package?.name ?? 'package'}" — devices get the updated package.` }
      : { ok: false, msg: res.body?.error || 'Add failed.' });
    if (res.ok) {
      setPkgPickFor(null);
      refreshJobs();
      notifyChanged();
    }
  };

  return (
    <>
      <div className="roster__section-head">Focus Area · Ingest Gate</div>
      {!focusAvailable ? (
        <div className="roster__empty">The Focus Area plugin is not installed on this server.</div>
      ) : (
        <div style={{ padding: '8px 10px 10px', display: 'grid', gap: 8 }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            {gateLive ? <Chip color={CYAN}>● gate live</Chip>
              : focusEnabled ? <Chip color={DIM}>○ gate off</Chip>
                : <Chip color={DIM}>plugin off</Chip>}
            <span style={{ fontSize: 11, opacity: 0.7, lineHeight: 1.35 }}>
              {gateLive
                ? `Feed traffic outside ${areas.length === 1 ? 'the area' : `${areas.length} areas`} is dropped at ingest.`
                : focusEnabled
                  ? 'No area set — all traffic flows. Draw an area to arm the gate.'
                  : 'Plugin disabled — the gate never drops anything.'}
            </span>
          </div>

          {areas.map((a, i) => (
            // eslint-disable-next-line react/no-array-index-key
            <div
              key={i}
              className="member obj-row"
              style={{ padding: '4px 0' }}
              onContextMenu={(e) => { e.preventDefault(); setRowMenu({ x: e.clientX, y: e.clientY, kind: 'area', item: a, index: i }); }}
            >
              <span className="member__avatar obj-chip" style={{ color: gateLive ? CYAN : undefined }}>◎</span>
              <div className="member__main">
                <div className="member__name" style={{ fontSize: 12 }}>
                  {a.name || (a.kind === 'circle' ? `Circle · ${a.radiusKm} km radius` : 'Rectangle')}
                </div>
                <div className="member__meta">
                  {a.kind === 'circle'
                    ? <span>{a.lat.toFixed(3)}, {a.lon.toFixed(3)}{a.name ? ` · ${a.radiusKm} km radius` : ''}</span>
                    : <span>{a.south.toFixed(2)},{a.west.toFixed(2)} → {a.north.toFixed(2)},{a.east.toFixed(2)}</span>}
                </div>
              </div>
              <div className="obj-actions">
                <button
                  type="button"
                  className="obj-btn"
                  title="Go to on map"
                  aria-label="Go to focus area on the map"
                  onClick={() => onGoTo?.(areaBounds(a))}
                >
                  ⌖
                </button>
                <button
                  type="button"
                  className="obj-btn"
                  title="Rename this area"
                  aria-label={`Rename focus area ${i + 1}`}
                  disabled={focusBusy}
                  onClick={() => renameFocusArea(i, a)}
                >
                  ✎
                </button>
                <button
                  type="button"
                  className="obj-btn"
                  title="Remove this area"
                  aria-label={`Remove focus area ${i + 1}`}
                  disabled={focusBusy}
                  onClick={() => removeFocusArea(i)}
                >
                  ✕
                </button>
              </div>
            </div>
          ))}

          {focusMsg && (
            <div style={{ fontSize: 12, color: focusMsg.ok ? TEAL : RED }}>{focusMsg.msg}</div>
          )}

          <div className="form-actions" style={{ marginTop: 2, flexWrap: 'wrap' }}>
            <button
              type="button"
              className="btn btn--sm"
              onClick={() => {
                setFocusMsg(null);
                window.dispatchEvent(new CustomEvent('fttak:focus-draw'));
              }}
            >
              ◎ Draw area
            </button>
            {areas.length > 0 && (
              <button type="button" className="btn btn--ghost btn--sm" disabled={focusBusy} onClick={clearFocus}>
                Clear
              </button>
            )}
            {isAdmin && (
              <button
                type="button"
                className="btn btn--ghost btn--sm"
                disabled={focusBusy}
                title={focusEnabled ? 'Stop the focus-area plugin' : 'Start the focus-area plugin'}
                onClick={toggleFocusPlugin}
              >
                {focusEnabled ? 'Disable plugin' : 'Enable plugin'}
              </button>
            )}
          </div>
        </div>
      )}

      <div className="roster__section-head">
        Elevation Packages{running > 0 ? ` · ${running} running` : ''}
      </div>
      {!isAdmin ? (
        <div className="roster__empty">Building DTED elevation packages requires the administrator role.</div>
      ) : (
        <div style={{ padding: '8px 10px 10px', display: 'grid', gap: 8 }}>
          <div style={{ fontSize: 11, opacity: 0.7, lineHeight: 1.4 }}>
            Draw a box to build DTED terrain from Copernicus GLO-30. The build
            makes the data — then add it to a new or existing{' '}
            <button
              type="button"
              onClick={onShowPackages}
              style={{ background: 'none', border: 'none', padding: 0, color: TEAL, cursor: 'pointer', font: 'inherit' }}
            >
              data package
            </button>{' '}
            or a mission to sync it to devices.
          </div>

          {jobs == null ? (
            <div style={{ fontSize: 12, opacity: 0.7 }}>Loading…</div>
          ) : recent.length === 0 ? (
            <div style={{ fontSize: 12, opacity: 0.7 }}>
              No elevation jobs yet — draw a box to build the first package.
            </div>
          ) : (
            recent.map((j) => (
              <div key={j.id} style={{ display: 'grid', gap: 4 }}>
                <div
                  className="member obj-row"
                  style={{ padding: '4px 0' }}
                  onContextMenu={(e) => { e.preventDefault(); setRowMenu({ x: e.clientX, y: e.clientY, kind: 'job', item: j }); }}
                >
                  <span className="member__avatar obj-chip">⛰</span>
                  <div className="member__main">
                    <div className="member__name" style={{ fontSize: 12 }} title={j.error || j.name}>
                      {j.name}
                    </div>
                    <div className="member__meta">
                      <span>DTED{j.level}</span>
                      {(j.status === 'running' || j.status === 'queued') && j.tilesTotal > 0 && (
                        <>
                          <span className="member__sep">•</span>
                          <span>{j.tilesDone}/{j.tilesTotal} tiles{j.stage ? ` · ${j.stage}` : ''}</span>
                        </>
                      )}
                      {j.status === 'failed' && j.error && (
                        <>
                          <span className="member__sep">•</span>
                          <span style={{ color: RED }}>{j.error}</span>
                        </>
                      )}
                    </div>
                  </div>
                  <div className="obj-actions" style={{ alignItems: 'center', gap: 6 }}>
                    {statusChip(j)}
                    <button
                      type="button"
                      className="obj-btn"
                      title="Go to area on map"
                      aria-label={`Go to the area of ${j.name} on the map`}
                      onClick={() => onGoTo?.({ bounds: [[j.west, j.south], [j.east, j.north]] })}
                    >
                      ⌖
                    </button>
                    {j.status === 'done' && (
                      <>
                        <button
                          type="button"
                          className={`obj-btn ${pkgPickFor === j.id ? 'obj-btn--active' : ''}`}
                          title="Add to an existing data package"
                          aria-label={`Add ${j.name} to an existing data package`}
                          onClick={() => openPkgPick(j)}
                        >
                          ➕
                        </button>
                        <button
                          type="button"
                          className="obj-btn"
                          title="Create a new data package from this DTED"
                          aria-label={`Create a new data package from ${j.name}`}
                          onClick={() => publishJob(j)}
                        >
                          📦
                        </button>
                        <button
                          type="button"
                          className={`obj-btn ${missionPickFor === j.id ? 'obj-btn--active' : ''}`}
                          title="Add to a mission (subscribed devices sync it)"
                          aria-label={`Add ${j.name} to a mission`}
                          onClick={() => openMissionPick(j)}
                        >
                          ◆
                        </button>
                      </>
                    )}
                    {j.status === 'done' && j.packageId && (
                      <button
                        type="button"
                        className="obj-btn obj-btn--danger"
                        title="Delete this job's own data package"
                        aria-label={`Delete the data package of ${j.name}`}
                        onClick={() => removePackage(j)}
                      >
                        ▣
                      </button>
                    )}
                    {j.status === 'running' || j.status === 'queued' ? (
                      <button
                        type="button"
                        className="obj-btn obj-btn--danger"
                        title="Cancel job"
                        aria-label={`Cancel elevation job ${j.name}`}
                        onClick={() => cancelElevationJob(j.id).then(refreshJobs)}
                      >
                        ✕
                      </button>
                    ) : (
                      <button
                        type="button"
                        className="obj-btn obj-btn--danger"
                        title="Remove job row"
                        aria-label={`Remove elevation job ${j.name}`}
                        onClick={() => removeJob(j)}
                      >
                        ✕
                      </button>
                    )}
                  </div>
                </div>
                {(j.status === 'running' || j.status === 'queued') && (
                  <Progress done={j.tilesDone ?? 0} total={j.tilesTotal ?? 0} />
                )}
                {pkgPickFor === j.id && (
                  <div style={{ display: 'flex', gap: 6, alignItems: 'center', paddingLeft: 28 }}>
                    {pkgList == null ? (
                      <span style={{ fontSize: 12, opacity: 0.7 }}>Loading packages…</span>
                    ) : pkgList.length === 0 ? (
                      <span style={{ fontSize: 12, opacity: 0.7 }}>No data packages yet — use 📦 to create one.</span>
                    ) : (
                      <>
                        <select
                          className="field__input"
                          style={{ flex: 1, minWidth: 0, fontSize: 12, padding: '2px 6px' }}
                          value={pkgSel}
                          onChange={(ev) => setPkgSel(ev.target.value)}
                        >
                          {pkgList.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
                        </select>
                        <button type="button" className="btn btn--sm" onClick={() => addToExistingPackage(j)}>
                          Add
                        </button>
                      </>
                    )}
                  </div>
                )}
                {missionPickFor === j.id && (
                  <div style={{ display: 'flex', gap: 6, alignItems: 'center', paddingLeft: 28 }}>
                    {missionList == null ? (
                      <span style={{ fontSize: 12, opacity: 0.7 }}>Loading missions…</span>
                    ) : missionList.length === 0 ? (
                      <span style={{ fontSize: 12, opacity: 0.7 }}>No missions — create one on the Missions tab first.</span>
                    ) : (
                      <>
                        <select
                          className="field__input"
                          style={{ flex: 1, minWidth: 0, fontSize: 12, padding: '2px 6px' }}
                          value={missionSel}
                          onChange={(ev) => setMissionSel(ev.target.value)}
                        >
                          {missionList.map((m) => <option key={m.name} value={m.name}>{m.name}</option>)}
                        </select>
                        <button type="button" className="btn btn--sm" onClick={() => attachToMission(j)}>
                          Attach
                        </button>
                      </>
                    )}
                  </div>
                )}
              </div>
            ))
          )}

          {elevMsg && (
            <div style={{ fontSize: 12, color: elevMsg.ok ? TEAL : RED }}>{elevMsg.msg}</div>
          )}

          <div className="form-actions" style={{ marginTop: 2, flexWrap: 'wrap' }}>
            <button
              type="button"
              className="btn btn--sm"
              onClick={() => window.dispatchEvent(new CustomEvent('fttak:elevation-draw'))}
            >
              ⛰ New package · draw a box
            </button>
            {cacheBytes > 0 && (
              <button
                type="button"
                className="btn btn--ghost btn--sm"
                title="Delete cached DEM/DTED tiles to free disk"
                onClick={clearCache}
              >
                Clear cache ({mb(cacheBytes)})
              </button>
            )}
            <Link className="btn btn--ghost btn--sm" to="/admin/elevation">Admin → Elevation</Link>
          </div>
        </div>
      )}

      {rowMenu && (
        <div className="map-menu" style={{ position: 'fixed', left: rowMenu.x, top: rowMenu.y, zIndex: 60 }}>
          {rowMenu.kind === 'area' ? (
            <>
              <div className="map-menu__head">{rowMenu.item.name || (rowMenu.item.kind === 'circle' ? 'Circle focus area' : 'Rectangle focus area')}</div>
              <button type="button" className="map-menu__item" onClick={() => { onGoTo?.(areaBounds(rowMenu.item)); setRowMenu(null); }}>◎ Go to on map</button>
              <button type="button" className="map-menu__item" onClick={() => { const { item, index } = rowMenu; setRowMenu(null); renameFocusArea(index, item); }}>✎ Rename</button>
              <button type="button" className="map-menu__item" onClick={() => { const { index } = rowMenu; setRowMenu(null); removeFocusArea(index); }}>✕ Remove</button>
            </>
          ) : (
            <>
              <div className="map-menu__head">{rowMenu.item.name}</div>
              <button type="button" className="map-menu__item" onClick={() => { const j = rowMenu.item; onGoTo?.({ bounds: [[j.west, j.south], [j.east, j.north]] }); setRowMenu(null); }}>◎ Go to area</button>
              {rowMenu.item.status === 'done' && (
                <>
                  <button type="button" className="map-menu__item" onClick={() => { const j = rowMenu.item; setRowMenu(null); openPkgPick(j); }}>➕ Add to data package</button>
                  <button type="button" className="map-menu__item" onClick={() => { const j = rowMenu.item; setRowMenu(null); publishJob(j); }}>📦 Create new data package</button>
                  <button type="button" className="map-menu__item" onClick={() => { const j = rowMenu.item; setRowMenu(null); openMissionPick(j); }}>◆ Add to mission</button>
                </>
              )}
              {rowMenu.item.status === 'done' && rowMenu.item.packageId && (
                <button type="button" className="map-menu__item" onClick={() => { const j = rowMenu.item; setRowMenu(null); removePackage(j); }}>▣ Delete data package</button>
              )}
              {(rowMenu.item.status === 'running' || rowMenu.item.status === 'queued') ? (
                <button type="button" className="map-menu__item" onClick={() => { cancelElevationJob(rowMenu.item.id).then(refreshJobs); setRowMenu(null); }}>✕ Cancel job</button>
              ) : (
                <button type="button" className="map-menu__item" onClick={() => { const j = rowMenu.item; setRowMenu(null); removeJob(j); }}>✕ Remove job row</button>
              )}
            </>
          )}
        </div>
      )}
    </>
  );
}
