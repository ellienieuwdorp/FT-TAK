// Roster TOOLS tab: compact right-sidebar surface for the operator map tools
// that otherwise live only on the left rail.
//   · Focus Area — the ingest-gate plugin's live status (same settings the
//     ◎ FocusAreaTool reads), with "Draw on map" (arms the rail tool via a
//     window event) and "Clear".
//   · Elevation packages — active/recent DTED jobs (polls the same
//     /api/elevation/jobs the ⛰ ElevationTool uses), "New package" arms the
//     rail tool's box draw; admin-gated exactly like the rail button.

import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import {
  getPlugins,
  getPluginSettings,
  savePluginSettings,
  getElevationJobs,
  cancelElevationJob,
  getMe,
} from '../api.js';
import { parseAreas } from './FocusAreaTool.jsx';

const CYAN = '#22d3ee';

export default function RosterTools({ onShowPackages }) {
  const [isAdmin, setIsAdmin] = useState(false);

  // --- focus area status (mirrors FocusAreaTool.refresh) -------------------
  const [focusAvailable, setFocusAvailable] = useState(true);
  const [focusEnabled, setFocusEnabled] = useState(false);
  const [areas, setAreas] = useState([]);
  const [focusBusy, setFocusBusy] = useState(false);
  const [focusMsg, setFocusMsg] = useState(null);

  // --- elevation jobs -------------------------------------------------------
  const [jobs, setJobs] = useState(null); // null = loading / not allowed
  const pollRef = useRef(null);

  const refreshFocus = async () => {
    const [settings, plugins] = await Promise.all([getPluginSettings('focus-area'), getPlugins()]);
    setFocusAvailable(settings != null);
    if (settings) setAreas(parseAreas(settings.values?.areas));
    const row = Array.isArray(plugins) ? plugins.find((p) => p.id === 'focus-area') : null;
    if (row) setFocusEnabled(row.enabled === true && row.removed !== true);
  };

  const refreshJobs = async () => {
    const r = await getElevationJobs();
    if (r) setJobs(r.jobs);
  };

  useEffect(() => {
    getMe().then((who) => setIsAdmin(who?.role === 'administrator'));
    refreshFocus();
  }, []);

  // Jobs: load when admin, poll while anything runs (tab unmounts on switch).
  useEffect(() => {
    if (!isAdmin) return undefined;
    refreshJobs();
    return () => clearInterval(pollRef.current);
  }, [isAdmin]);

  useEffect(() => {
    clearInterval(pollRef.current);
    if (isAdmin && (jobs ?? []).some((j) => j.status === 'queued' || j.status === 'running')) {
      pollRef.current = setInterval(refreshJobs, 4000);
    }
    return () => clearInterval(pollRef.current);
  }, [isAdmin, jobs]);

  const gateLive = focusEnabled && areas.length > 0;

  const clearFocus = async () => {
    // eslint-disable-next-line no-alert
    if (!window.confirm('Clear the focus area? The ingest gate turns off and all traffic flows again.')) return;
    setFocusBusy(true);
    setFocusMsg(null);
    const res = await savePluginSettings('focus-area', { areas: '' });
    setFocusBusy(false);
    if (res.ok) {
      setFocusMsg({ ok: true, msg: 'Focus area cleared — gate off.' });
      refreshFocus();
    } else {
      setFocusMsg({
        ok: false,
        msg: res.status === 403 ? 'Clear failed — admin role required.' : res.body?.error || 'Clear failed.',
      });
    }
  };

  const fmtArea = (a) =>
    a.kind === 'circle'
      ? `circle · ${a.lat.toFixed(3)}, ${a.lon.toFixed(3)} · ${a.radiusKm} km`
      : `bbox · ${a.south.toFixed(2)},${a.west.toFixed(2)} → ${a.north.toFixed(2)},${a.east.toFixed(2)}`;

  const recent = (jobs ?? []).slice(0, 6);

  return (
    <>
      <div className="roster__section-head">Focus Area · Ingest Gate</div>
      <div style={{ padding: '6px 10px', display: 'grid', gap: 8, fontSize: 12 }}>
        {!focusAvailable ? (
          <div style={{ opacity: 0.7 }}>The Focus Area plugin is not installed on this server.</div>
        ) : (
          <>
            <div>
              <span style={{ opacity: 0.7 }}>Status: </span>
              <b style={{ color: gateLive ? CYAN : undefined }}>
                {gateLive ? 'LIVE — events outside the area are dropped'
                  : focusEnabled ? 'enabled · no area set (gate off)' : 'plugin disabled'}
              </b>
            </div>
            {areas.map((a, i) => (
              // eslint-disable-next-line react/no-array-index-key
              <div key={i} style={{ opacity: 0.85 }}>{fmtArea(a)}</div>
            ))}
            {focusMsg && (
              <div style={{ color: focusMsg.ok ? '#35c3b0' : '#ef4444' }}>{focusMsg.msg}</div>
            )}
            <div className="form-actions" style={{ marginTop: 2 }}>
              <button
                type="button"
                className="btn btn--sm"
                onClick={() => {
                  setFocusMsg(null);
                  window.dispatchEvent(new CustomEvent('fttak:focus-draw'));
                }}
              >
                {areas.length ? 'Redraw on map' : 'Draw on map'}
              </button>
              {areas.length > 0 && (
                <button type="button" className="btn btn--ghost btn--sm" disabled={focusBusy} onClick={clearFocus}>
                  Clear
                </button>
              )}
            </div>
          </>
        )}
      </div>

      <div className="roster__section-head">Elevation Packages</div>
      <div style={{ padding: '6px 10px', display: 'grid', gap: 8, fontSize: 12 }}>
        {!isAdmin ? (
          <div style={{ opacity: 0.7 }}>Building DTED elevation packages requires the administrator role.</div>
        ) : (
          <>
            <div style={{ opacity: 0.8 }}>
              DTED from Copernicus GLO-30 — packages land on{' '}
              <button
                type="button"
                className="btn btn--ghost btn--sm"
                style={{ padding: '0 4px' }}
                onClick={onShowPackages}
              >
                Packages
              </button>{' '}
              and sync to devices.
            </div>
            {jobs == null ? (
              <div style={{ opacity: 0.7 }}>Loading…</div>
            ) : recent.length === 0 ? (
              <div style={{ opacity: 0.7 }}>No elevation jobs yet.</div>
            ) : (
              recent.map((j) => (
                <div key={j.id} style={{ display: 'flex', gap: 6, alignItems: 'baseline' }}>
                  <span style={{ flex: 1, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                    {j.name} · DTED{j.level}
                  </span>
                  <span style={{ opacity: 0.7, whiteSpace: 'nowrap' }}>
                    {j.status === 'running' || j.status === 'queued'
                      ? `${j.tilesDone}/${j.tilesTotal}${j.stage ? ` ${j.stage}` : ''}`
                      : j.status}
                  </span>
                  {(j.status === 'running' || j.status === 'queued') && (
                    <button
                      type="button"
                      className="btn btn--ghost btn--sm"
                      title="Cancel job"
                      onClick={() => cancelElevationJob(j.id).then(refreshJobs)}
                    >
                      ✕
                    </button>
                  )}
                </div>
              ))
            )}
            <div className="form-actions" style={{ marginTop: 2 }}>
              <button
                type="button"
                className="btn btn--sm"
                onClick={() => window.dispatchEvent(new CustomEvent('fttak:elevation-draw'))}
              >
                New package (draw on map)
              </button>
              <Link className="btn btn--ghost btn--sm" to="/admin/elevation">Admin → Elevation</Link>
            </div>
          </>
        )}
      </div>
    </>
  );
}
