// Operator view — the full-bleed tactical map with a floating LIVE chip, the
// right-hand roster (members / markers), and the bottom comms panel.

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import TakMap from '../components/TakMap.jsx';
import Roster from '../components/Roster.jsx';
import Comms from '../components/Comms.jsx';
import Timeline from '../components/Timeline.jsx';
import MapSearch from '../components/MapSearch.jsx';
import { alertTypeLabel, coord, isStale } from '../format.js';

const LIVE_STATE = {
  connected: 'LIVE',
  connecting: 'LINKING',
  reconnecting: 'RELINKING',
  disconnected: 'OFFLINE',
};

export default function Operator({
  members,
  cotEvents,
  audit,
  markers,
  chat,
  connState,
  onChatSent,
  onDeleteMarker,
  missions,
  missionItems,
  missionDetails,
  hiddenMissions,
  expandedMissions,
  onToggleMissionHidden,
  onToggleMissionExpanded,
  onMissionsChanged,
  hiddenUids,
  alerts,
  casevacs,
  channels,
  onDeleteCasevac,
  onCancelAlert,
}) {
  // Phones/small tablets start with the roster collapsed — the map is the point.
  const [collapsed, setCollapsed] = useState(() => typeof window !== 'undefined' && window.innerWidth < 820);
  // The map-rail Map Studio button only switches the roster's tab (Roster.jsx)
  // — if the roster itself is collapsed that tab switch is invisible, so also
  // expand it here.
  useEffect(() => {
    const onOpenStudio = () => setCollapsed(false);
    window.addEventListener('fttak:open-studio', onOpenStudio);
    return () => window.removeEventListener('fttak:open-studio', onOpenStudio);
  }, []);
  const mapHandle = useRef(null); // live maplibre map (for roster "Go to")
  const [mapObj, setMapObj] = useState(null); // reactive handle for tools that need the map (Map Studio draw)
  const [chatTarget, setChatTarget] = useState(null); // { uid, callsign, ts } → Comms preselect

  const handleGoTo = useCallback((m) => {
    const map = mapHandle.current;
    if (!map) return;
    // Extent-aware go-to (geofences): fit the whole shape — centering a
    // multi-km fence at a fixed zoom leaves its ring entirely off-screen.
    if (Array.isArray(m.bounds)) {
      map.fitBounds(m.bounds, { padding: 60, duration: 900, maxZoom: 16 });
      return;
    }
    const lat = m.lastPoint?.lat ?? m.lat;
    const lon = m.lastPoint?.lon ?? m.lon;
    if (!Number.isFinite(lat) || !Number.isFinite(lon)) return;
    map.flyTo({ center: [lon, lat], zoom: Math.max(map.getZoom(), 14), duration: 900 });
  }, []);

  const handleChatWith = useCallback((m) => {
    setChatTarget({ uid: m.uid, callsign: m.callsign, ts: Date.now() });
  }, []);
  const [replay, setReplay] = useState(null); // { members, markers } when replaying
  const [dismissed, setDismissed] = useState(() => new Set()); // alert uids dismissed
  const [toasts, setToasts] = useState([]); // [{ uid, title }] casevac arrivals
  const seenCasevacRef = useRef(null); // uids seen (null until first load)
  const connected = connState === 'connected';
  const replaying = replay != null;

  // Active alerts drive the banner + the pulsing map treatment (live only).
  const activeAlerts = useMemo(() => (alerts ?? []).filter((a) => a.active), [alerts]);
  const bannerAlerts = activeAlerts.filter((a) => !dismissed.has(a.uid));
  const alertUids = useMemo(() => new Set(activeAlerts.map((a) => a.uid)), [activeAlerts]);

  // CasEvac arrivals → a light toast (don't toast the backlog on first load).
  useEffect(() => {
    const list = casevacs ?? [];
    if (seenCasevacRef.current === null) {
      seenCasevacRef.current = new Set(list.map((c) => c.uid));
      return;
    }
    const fresh = list.filter((c) => !seenCasevacRef.current.has(c.uid));
    if (fresh.length === 0) return;
    for (const c of fresh) seenCasevacRef.current.add(c.uid);
    setToasts((prev) => [...prev, ...fresh.map((c) => ({ uid: c.uid, title: c.title || 'CASEVAC' }))]);
    const ids = fresh.map((c) => c.uid);
    const timer = setTimeout(
      () => setToasts((prev) => prev.filter((t) => !ids.includes(t.uid))),
      6000
    );
    return () => clearTimeout(timer);
  }, [casevacs]);
  // Members chip counts live presence only — standby (5min-24h) EUDs in the
  // list don't inflate the on-network number.
  const onlineCount = (members ?? []).filter((m) => !isStale(m.lastSeen)).length;

  // During replay the map shows the reconstructed window state, not live data;
  // the roster/comms stay live (they track the current net).
  const mapMembers = replaying ? replay.members : members;
  const mapMarkers = replaying ? replay.markers : markers;
  const handleReplayChange = useCallback((r) => setReplay(r), []);

  return (
    <div className="operator">
      <TakMap
        members={mapMembers}
        markers={mapMarkers}
        onReady={(m) => { mapHandle.current = m; setMapObj(m); }}
        onDeleteMarker={onDeleteMarker}
        missions={missions}
        onMissionsChanged={onMissionsChanged}
        // Channel/mission visibility stays in force during replay — besides
        // matching what the operator chose to see, it keeps the DOM marker
        // count bounded (a dense feed like AIS re-rendered every scrub tick
        // makes pins visibly lag the canvas while panning).
        hiddenUids={hiddenUids}
        alertUids={replaying ? undefined : alertUids}
        casevacs={casevacs}
        onDeleteCasevac={onDeleteCasevac}
        onCancelAlert={onCancelAlert}
      />

      {bannerAlerts.length > 0 && (
        <div className="alert-banners">
          {bannerAlerts.map((a) => (
            <div className="alert-banner" key={a.uid}>
              <span className="alert-banner__icon">⚠</span>
              <span className="alert-banner__text">
                EMERGENCY — {alertTypeLabel(a.type)} · {a.callsign || a.uid}
                <span className="alert-banner__loc"> at {coord(a.lat, a.lon)}</span>
              </span>
              {/* Primary: clear it server-side so it doesn't return on refresh. */}
              <button
                type="button"
                className="alert-banner__cancel"
                onClick={() => onCancelAlert && onCancelAlert(a.uid)}
                title="Clear this emergency server-side (won't return on refresh)"
              >
                Cancel
              </button>
              {/* Secondary: hide for this session only — the alert stays active. */}
              <button
                type="button"
                className="alert-banner__dismiss"
                onClick={() => setDismissed((prev) => new Set(prev).add(a.uid))}
                aria-label="Hide for now"
                title="Hide for now (stays active until cancelled)"
              >
                ✕
              </button>
            </div>
          ))}
        </div>
      )}

      {toasts.length > 0 && (
        <div className="toasts">
          {toasts.map((t) => (
            <div className="toast" key={t.uid}>
              <span className="toast__tag">MEDEVAC</span>
              <span className="toast__text">{t.title}</span>
            </div>
          ))}
        </div>
      )}

      <div className={`live-chip ${replaying ? 'live-chip--replay' : ''}`}>
        <span
          className={`live-chip__dot ${replaying ? 'live-chip__dot--replay' : connected ? '' : 'live-chip__dot--off'}`}
        />
        {replaying ? 'REPLAY' : connected ? 'LIVE' : LIVE_STATE[connState] ?? 'OFFLINE'}
        <span className="live-chip__state">
          {(mapMembers?.length ?? 0)} MEMBERS · {(mapMarkers?.length ?? 0)} MARKERS
        </span>
      </div>

      <MapSearch mapRef={mapHandle} onGoTo={handleGoTo} members={members} markers={markers} />

      <Timeline onReplayChange={handleReplayChange} />

      <Roster
        members={members}
        markers={markers}
        channels={channels}
        collapsed={collapsed}
        onToggleCollapse={() => setCollapsed((v) => !v)}
        onDeleteMarker={onDeleteMarker}
        missions={missions}
        missionItems={missionItems}
        missionDetails={missionDetails}
        hiddenMissions={hiddenMissions}
        expandedMissions={expandedMissions}
        onToggleMissionHidden={onToggleMissionHidden}
        onToggleMissionExpanded={onToggleMissionExpanded}
        onMissionsChanged={onMissionsChanged}
        casevacs={casevacs}
        onCancelCasevac={onDeleteCasevac}
        alerts={alerts}
        onCancelAlert={onCancelAlert}
        onChatWith={handleChatWith}
        onGoTo={handleGoTo}
        map={mapObj}
      />

      <Comms chat={chat} cotEvents={cotEvents} audit={audit} onSent={onChatSent} members={members} chatTarget={chatTarget} onGoTo={handleGoTo} />
    </div>
  );
}
