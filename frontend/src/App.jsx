// FT-TAK application shell: a router with the operator map at `/` and the admin
// console under `/admin`. App owns the always-on realtime subscription (so the
// connection dot and the CoT board stay warm across route changes), polls the
// REST snapshot as a fallback, and folds live presence frames into the EUD
// roster. Admin pages fetch their own data on mount.

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { BrowserRouter, Routes, Route, Navigate } from 'react-router-dom';
import TopBar from './components/TopBar.jsx';
import ErrorBoundary from './components/ErrorBoundary.jsx';
import { ConfirmProvider } from './components/ConfirmDialog.jsx';
import AdminLayout from './components/AdminLayout.jsx';
import Operator from './pages/Operator.jsx';
import VideoWall from './pages/VideoWall.jsx';
import MobileChat from './pages/MobileChat.jsx';
import SetupWizard from './pages/SetupWizard.jsx';
import Login from './pages/Login.jsx';
import Dashboard from './pages/admin/Dashboard.jsx';
import Devices from './pages/admin/Devices.jsx';
import Missions from './pages/admin/Missions.jsx';
import Federations from './pages/admin/Federations.jsx';
import DataPackages from './pages/admin/DataPackages.jsx';
import Import from './pages/admin/Import.jsx';
import Packages from './pages/admin/Packages.jsx';
import Profiles from './pages/admin/Profiles.jsx';
import Users from './pages/admin/Users.jsx';
import AccessControl from './pages/admin/AccessControl.jsx';
import Dispatch from './pages/admin/Dispatch.jsx';
import ApiKeys from './pages/admin/ApiKeys.jsx';
import Network from './pages/admin/Network.jsx';
import OfflineMaps from './pages/admin/OfflineMaps.jsx';
import Elevation from './pages/admin/Elevation.jsx';
import SecurityMap from './pages/admin/SecurityMap.jsx';
import Alerts from './pages/admin/Alerts.jsx';
import Geofences from './pages/admin/Geofences.jsx';
import Casevac from './pages/admin/Casevac.jsx';
import Videos from './pages/admin/Videos.jsx';
import Meshtastic from './pages/admin/Meshtastic.jsx';
import Gateways from './pages/admin/Gateways.jsx';
import VideoRecordings from './pages/admin/VideoRecordings.jsx';
import MapSources from './pages/admin/MapSources.jsx';
import Security from './pages/admin/Security.jsx';
import Plugins from './pages/admin/Plugins.jsx';
import MediaMtx from './pages/admin/MediaMtx.jsx';
import MapStudio from './pages/admin/MapStudio.jsx';
import PluginDetail from './pages/admin/PluginDetail.jsx';
import Settings from './pages/admin/Settings.jsx';
import Schedules from './pages/admin/Schedules.jsx';
import Development from './pages/admin/Development.jsx';
import Logs from './pages/admin/Logs.jsx';
import Docs from './pages/admin/Docs.jsx';
import { startRealtime } from './realtime.js';
import { useTheme } from './branding.js';
import { useIsMobile } from './mobile.js';
import MobileTabBar from './components/MobileTabBar.jsx';
import { useSettings } from './settings.js';
import {
  getMe,
  getEuds,
  getRecentCot,
  getChat,
  getEvents,
  getAudit,
  deleteMarker,
  getMissionsOverview,
  getMissionItems,
  getMissionDetail,
  getAlerts,
  cancelAlert,
  getCasevacs,
  deleteCasevac,
  getChannels,
  getSetupStatus,
  logout,
} from './api.js';
import { isPresenceType, isChatType, isTaskingType, isAlertType, isCasevacType } from './format.js';
import { loadCachedFrames, saveCachedFrames, SAVE_INTERVAL_MS } from './trackCache.js';
import { UNASSIGNED, useHiddenChannels } from './channelfilter.js';

const POLL_MS = 5000;
const MISSION_POLL_MS = 10000;
const HIDDEN_MISSIONS_KEY = 'fttak.missions.hidden';

/** The persisted list of hidden mission names. */
function loadHiddenMissions() {
  try {
    const v = JSON.parse(localStorage.getItem(HIDDEN_MISSIONS_KEY));
    return Array.isArray(v) ? v.filter((n) => typeof n === 'string') : [];
  } catch {
    return [];
  }
}

/**
 * Epoch ms for a CoT/presence timestamp; missing or unparsable → 0, so any
 * frame with a real time always beats one without.
 */
function timeMs(v) {
  const t = Date.parse(v);
  return Number.isNaN(t) ? 0 : t;
}

/** Fold a live self-position frame into the EUD roster (keyed by uid). */
function foldPresence(euds, f) {
  const point = { lat: f.lat, lon: f.lon, hae: f.hae };
  const hasPoint = f.lat != null && f.lon != null && !(f.lat === 0 && f.lon === 0);
  const idx = euds.findIndex((e) => e.uid === f.uid);
  if (idx === -1) {
    return [
      ...euds,
      {
        uid: f.uid,
        callsign: f.callsign,
        teamName: f.teamName,
        teamRole: f.teamRole,
        lastPoint: point,
        lastSeen: f.time,
      },
    ];
  }
  const next = euds.slice();
  const cur = next[idx];
  // Monotonic: never regress a member to an older report (out-of-order frame).
  if (timeMs(cur.lastSeen) > timeMs(f.time)) return euds;
  next[idx] = {
    ...cur,
    callsign: f.callsign ?? cur.callsign,
    teamName: f.teamName ?? cur.teamName,
    teamRole: f.teamRole ?? cur.teamRole,
    lastPoint: hasPoint ? point : cur.lastPoint,
    lastSeen: f.time,
  };
  return next;
}

export default function App() {
  const { theme, toggleTheme } = useTheme();
  const settings = useSettings();
  const isMobile = useIsMobile();
  const [me, setMe] = useState(null); // null=loading, then { authenticated, username, role, raw }
  const [connState, setConnState] = useState('connecting');
  const [euds, setEuds] = useState([]);
  // Seeded from the local track cache so a reload shows the full board (incl.
  // live-only AIS/ADS-B fleets) immediately — one reconcile instead of
  // thousands of trickling live updates. Live/poll frames newest-win over it.
  const [cot, setCot] = useState(() => {
    const m = new Map();
    for (const f of loadCachedFrames()) m.set(f.uid, f);
    return m;
  });
  const [chat, setChat] = useState([]);
  const [cotEvents, setCotEvents] = useState([]); // COT EVENTS feed (live + backfill)
  const [audit, setAudit] = useState([]); // AUDIT feed
  const [setup, setSetup] = useState(undefined); // undefined=loading, null=unknown

  // Missions: overview list + lazily-fetched item frames (only for missions
  // that are expanded in the roster OR hidden on the map — keeps polling
  // cheap), plus the persisted hidden set and the roster's expansion state.
  const [missions, setMissions] = useState([]);
  const [missionItems, setMissionItems] = useState({}); // name -> CoT frames
  const [missionDetails, setMissionDetails] = useState({}); // name -> detail (expanded only)
  const [hiddenMissions, setHiddenMissions] = useState(loadHiddenMissions);
  const [expandedMissions, setExpandedMissions] = useState([]);

  // Channel visibility: the available channel list (for the control) + a
  // uid→channels map learned from live SignalR frames (REST frames don't carry
  // channels). Hidden channels suppress their CoT on the map.
  const [channels, setChannels] = useState([]);
  // uid -> [channel names]. Seeded from the local track cache so restored
  // AIS/ADS-B tracks keep their channel instead of landing in "Unassigned".
  const [uidChannels, setUidChannels] = useState(() => {
    const m = new Map();
    for (const f of loadCachedFrames()) {
      if (Array.isArray(f.channels) && f.channels.length > 0) m.set(f.uid, f.channels);
    }
    return m;
  });
  const hiddenChannels = useHiddenChannels();
  const expandedRef = useRef(expandedMissions);
  expandedRef.current = expandedMissions;
  const hiddenRef = useRef(hiddenMissions);
  hiddenRef.current = hiddenMissions;

  const refreshMissions = useCallback(async () => {
    const ov = await getMissionsOverview();
    if (ov) setMissions((prev) => (JSON.stringify(prev) === JSON.stringify(ov) ? prev : ov));
    const known = (n) => !ov || ov.some((m) => m.name === n);
    const expanded = expandedRef.current.filter(known);
    // Expanded missions get the full detail (its mapItems double as the item
    // set); hidden-but-collapsed missions only need the lighter items list for
    // map filtering. Keeps per-open-mission polling cheap.
    const itemOnly = hiddenRef.current.filter((n) => known(n) && !expanded.includes(n));
    const [details, items] = await Promise.all([
      Promise.all(expanded.map(async (n) => [n, await getMissionDetail(n)])),
      Promise.all(itemOnly.map(async (n) => [n, await getMissionItems(n)])),
    ]);
    setMissionDetails((prev) => {
      const next = { ...prev };
      for (const [n, d] of details) if (d) next[n] = d;
      return JSON.stringify(prev) === JSON.stringify(next) ? prev : next;
    });
    setMissionItems((prev) => {
      const next = { ...prev };
      for (const [n, d] of details) if (d) next[n] = d.mapItems ?? [];
      for (const [n, it] of items) if (it) next[n] = it;
      return JSON.stringify(prev) === JSON.stringify(next) ? prev : next;
    });
  }, []);
  const refreshMissionsRef = useRef(refreshMissions);
  refreshMissionsRef.current = refreshMissions;

  // 10s mission poll; re-runs immediately when the interesting set changes
  // (a mission gets expanded or hidden) so items appear without a wait.
  useEffect(() => {
    refreshMissions();
    const timer = setInterval(refreshMissions, MISSION_POLL_MS);
    return () => clearInterval(timer);
  }, [refreshMissions, expandedMissions, hiddenMissions]);

  const toggleMissionHidden = useCallback((name) => {
    setHiddenMissions((prev) => {
      const next = prev.includes(name) ? prev.filter((n) => n !== name) : [...prev, name];
      try {
        localStorage.setItem(HIDDEN_MISSIONS_KEY, JSON.stringify(next));
      } catch {
        /* storage unavailable — hide stays session-local */
      }
      return next;
    });
  }, []);

  const toggleMissionExpanded = useCallback((name) => {
    setExpandedMissions((prev) =>
      prev.includes(name) ? prev.filter((n) => n !== name) : [...prev, name]
    );
  }, []);

  // Mission-hidden uids: everything in a hidden mission's item set, minus any
  // uid that a (known) visible mission also contains.
  const missionHiddenUids = useMemo(() => {
    const hidden = new Set();
    for (const n of hiddenMissions) {
      for (const f of missionItems[n] ?? []) if (f?.uid) hidden.add(f.uid);
    }
    if (hidden.size > 0) {
      for (const [n, frames] of Object.entries(missionItems)) {
        if (hiddenMissions.includes(n)) continue;
        if (!missions.some((m) => m.name === n)) continue; // stale entry of a deleted mission
        for (const f of frames ?? []) if (f?.uid) hidden.delete(f.uid);
      }
    }
    return hidden;
  }, [hiddenMissions, missionItems, missions]);

  // Chat history comes from the REST endpoint (newest last); the hub only
  // signals *that* a GeoChat (b-t-f) frame arrived — on seeing one we refetch
  // rather than parse message text out of the CoT frame. State only moves
  // when the payload actually differs, so a quiet net doesn't re-render.
  const refreshChat = useCallback(
    () =>
      getChat(200).then((c) => {
        if (c) setChat((prev) => (JSON.stringify(prev) === JSON.stringify(c) ? prev : c));
      }),
    []
  );

  // Emergency alerts + CasEvac reports: polled with the rest, and refetched
  // the instant a b-a-… / b-r-f-h-c… frame arrives on the hub.
  const [alerts, setAlerts] = useState([]);
  const [casevacs, setCasevacs] = useState([]);
  const refreshAlerts = useCallback(
    () =>
      getAlerts().then((a) => {
        if (a) setAlerts((prev) => (JSON.stringify(prev) === JSON.stringify(a) ? prev : a));
      }),
    []
  );
  const refreshCasevacs = useCallback(
    () =>
      getCasevacs().then((c) => {
        if (c) setCasevacs((prev) => (JSON.stringify(prev) === JSON.stringify(c) ? prev : c));
      }),
    []
  );
  const refreshAlertsRef = useRef(refreshAlerts);
  refreshAlertsRef.current = refreshAlerts;
  const refreshCasevacsRef = useRef(refreshCasevacs);
  refreshCasevacsRef.current = refreshCasevacs;

  // Who am I — getMe adapts the OTS /api/me user object to { authenticated,
  // username, role, raw } and already maps a 401/offline null to logged-out;
  // the ?? is belt-and-braces.
  const refreshMe = () => getMe().then((m) => setMe(m ?? { authenticated: false }));

  useEffect(() => {
    refreshMe();
  }, []);

  // COT EVENTS + AUDIT: one-time backfill of recent history; SignalR streams
  // new entries live thereafter (onEvent/onAudit prepend).
  useEffect(() => {
    getEvents(200).then((e) => e && setCotEvents(e));
    getAudit(200).then((a) => a && setAudit(a));
  }, []);

  const handleLogout = async () => {
    await logout();
    setMe({ authenticated: false });
  };

  // First-run gate: if the server has no administrator yet, show the wizard.
  useEffect(() => {
    let alive = true;
    getSetupStatus().then((s) => {
      if (alive) setSetup(s ?? null);
    });
    return () => {
      alive = false;
    };
  }, []);

  // REST snapshot + 5s fallback poll (live SignalR is preferred but this keeps
  // the board correct even if the hub is down). Every setter bails out with
  // the previous state when the payload is unchanged — the poll used to
  // replace state wholesale each tick, re-rendering the map overlay and both
  // panels every 5 seconds (the screen-flicker report).
  useEffect(() => {
    let alive = true;
    const load = async () => {
      // "Show standby devices" widens the EUD window from 5 minutes to 24h;
      // toggling it re-runs this effect, so the roster updates immediately.
      const [e, recent, msgs] = await Promise.all([
        getEuds(settings.showStandby),
        getRecentCot(200),
        getChat(200),
      ]);
      if (!alive) return;
      if (e) {
        // Snapshot decides membership (devices enter/leave the window), but
        // per-entry it's newest-wins: a poll that started before a realtime
        // presence frame must not drag a member back to its older report.
        setEuds((prev) => {
          const byUid = new Map(prev.map((x) => [x.uid, x]));
          const merged = e.map((x) => {
            const old = byUid.get(x.uid);
            return old && timeMs(old.lastSeen) > timeMs(x.lastSeen) ? old : x;
          });
          return JSON.stringify(prev) === JSON.stringify(merged) ? prev : merged;
        });
      }
      if (msgs) setChat((prev) => (JSON.stringify(prev) === JSON.stringify(msgs) ? prev : msgs));
      if (recent) {
        setCot((prev) => {
          // Merge, keeping the existing frame object (and so downstream memo
          // identity) wherever the incoming frame is identical. Monotonic per
          // uid: a poll snapshot fetched before a realtime update resolved
          // must not overwrite the newer frame with its stale copy (the
          // "object jumps back after update" report). Same-time revisions
          // still apply; only strictly older frames are dropped.
          let changed = false;
          const next = new Map(prev);
          for (const f of recent) {
            if (!f?.uid) continue;
            // Chat/tasking frames never render as markers (the `markers` memo
            // filters them) — keeping them out of `cot` avoids churning that
            // memo and reconciling the map when only chat traffic changed.
            if (isChatType(f.type) || isTaskingType(f.type)) continue;
            const old = next.get(f.uid);
            if (old && timeMs(old.time) > timeMs(f.time)) continue;
            if (!old || JSON.stringify(old) !== JSON.stringify(f)) {
              next.set(f.uid, f);
              changed = true;
            }
          }
          return changed ? next : prev;
        });

        // REST frames carry channels too (the journal stores them) — learn
        // them here as well, or backfilled plugin tracks (AIS/ADS-B) sit in
        // "Unassigned" until a live frame happens to arrive for that uid.
        setUidChannels((prev) => {
          let next = null;
          for (const f of recent) {
            if (!f?.uid || !Array.isArray(f.channels) || f.channels.length === 0) continue;
            const cur = (next ?? prev).get(f.uid);
            if (cur && JSON.stringify(cur) === JSON.stringify(f.channels)) continue;
            next ??= new Map(prev);
            next.set(f.uid, f.channels);
          }
          return next ?? prev;
        });
      }
    };
    load();
    const timer = setInterval(load, POLL_MS);
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, [settings.showStandby]);

  // Persist the board to the local track cache on a timer (never per-change —
  // serializing thousands of frames on every update would cost more than it
  // saves). A ref always holds the latest map; the interval snapshots it.
  const cotCacheRef = useRef(cot);
  cotCacheRef.current = cot;
  useEffect(() => {
    const t = setInterval(() => saveCachedFrames(cotCacheRef.current), SAVE_INTERVAL_MS);
    const onHide = () => saveCachedFrames(cotCacheRef.current); // flush on tab close
    window.addEventListener('pagehide', onHide);
    return () => {
      clearInterval(t);
      window.removeEventListener('pagehide', onHide);
    };
  }, []);

  // Stale sweep: drop frames whose CoT stale time has passed (plus a small
  // grace period) so feed tracks (AIS/ADS-B) disappear when their feed stops —
  // nothing else ever evicts from `cot`, which left ghost boats on the map.
  useEffect(() => {
    const t = setInterval(() => {
      setCot((prev) => {
        const now = Date.now();
        let next = null;
        for (const [uid, f] of prev) {
          const s = f?.stale ? Date.parse(f.stale) : NaN;
          if (!Number.isNaN(s) && now > s + 60_000) {
            next ??= new Map(prev);
            next.delete(uid);
          }
        }
        return next ?? prev;
      });
    }, 60_000);
    return () => clearInterval(t);
  }, []);

  // Alerts + CasEvac poll (lightweight; realtime frames refetch on demand).
  useEffect(() => {
    refreshAlerts();
    refreshCasevacs();
    const timer = setInterval(() => {
      refreshAlerts();
      refreshCasevacs();
    }, POLL_MS);
    return () => clearInterval(timer);
  }, [refreshAlerts, refreshCasevacs]);

  // The channel list for the operator visibility control (rarely changes).
  useEffect(() => {
    getChannels().then((c) => {
      if (c) setChannels((prev) => (JSON.stringify(prev) === JSON.stringify(c) ? prev : c));
    });
  }, []);

  // Evict cached/live-held frames tagged with a channel the user no longer
  // holds — e.g. an admin's grant gets revoked in Access Control while their
  // tab stays open. The server already stops sending new frames for it, but
  // without this, frames already sitting in `cot` (seeded from the local
  // track cache, or received before the grant was pulled) keep rendering as
  // "stale" map pins and keep listing the channel in the roster's CHANNELS
  // filter — looking exactly like the access was never actually revoked.
  // Mirrors the server's WebChannelScope.CanSee: untagged (no channels array)
  // rides __ANON__ and always stays; an explicitly empty array is a muted
  // sender (visible to nobody); a tagged frame needs real overlap with the
  // current visible set. Runs whenever the authoritative list changes —
  // including the very first load, where it's a no-op.
  useEffect(() => {
    if (channels.length === 0) return; // not loaded yet
    const visible = new Set(channels.map((c) => c.name));
    const stillVisible = (chans) => {
      if (chans == null) return true;
      if (!Array.isArray(chans) || chans.length === 0) return false;
      return chans.some((c) => visible.has(c));
    };
    setCot((prev) => {
      let next = null;
      for (const [uid, frame] of prev) {
        if (!stillVisible(frame.channels)) {
          next ??= new Map(prev);
          next.delete(uid);
        }
      }
      return next ?? prev;
    });
    setUidChannels((prev) => {
      let next = null;
      for (const [uid, chans] of prev) {
        if (!stillVisible(chans)) {
          next ??= new Map(prev);
          next.delete(uid);
        }
      }
      return next ?? prev;
    });
  }, [channels]);

  // Realtime: latest CoT per uid, presence folded into the roster live.
  // Hub frames are BATCHED (400ms flush): a dense net (an AIS relay pushes
  // 10+ frames/sec) would otherwise re-render the whole tree per frame —
  // visible as screen flicker — so state commits at most ~2.5×/sec, with the
  // same newest-wins semantics applied across each batch.
  const cotBatchRef = useRef({ frames: [], timer: null });
  // Gateway pushes (register/heartbeat/update) fire per-gateway with no
  // batching — a fleet of N gateways heartbeating independently every
  // ~30s each still means a push every few seconds, and each one drove a
  // full reload + re-render of the whole Gateways admin page (the reported
  // "whole UI flickers while the gateway pane is open"). Same fix as the CoT
  // batching above: coalesce into at most one dispatch per second.
  const gatewayBatchRef = useRef({ timer: null });
  useEffect(() => {
    const flush = () => {
      const batch = cotBatchRef.current.frames;
      cotBatchRef.current = { frames: [], timer: null };
      if (batch.length === 0) return;

      // Only frames that can render as map markers belong in `cot`. Chat and
      // tasking frames are excluded by the `markers` memo anyway, so storing
      // them here does nothing but change the `cot` reference — which recomputes
      // `markers` into a fresh array and reconciles the ENTIRE map on every chat
      // message (the reported "flicker while chatting"). Skip them.
      const mapFrames = batch.filter((f) => !isChatType(f.type) && !isTaskingType(f.type));
      if (mapFrames.length) {
        setCot((prev) => {
          let next = null;
          for (const frame of mapFrames) {
            const old = (next ?? prev).get(frame.uid);
            if (old && timeMs(old.time) > timeMs(frame.time)) continue;
            next ??= new Map(prev);
            next.set(frame.uid, frame);
          }
          return next ?? prev;
        });
      }

      const presence = batch.filter((f) => isPresenceType(f.type));
      if (presence.length) setEuds((prev) => presence.reduce((p, f) => foldPresence(p, f), prev));
      if (batch.some((f) => isChatType(f.type))) refreshChat();

      // Learn uids' channels from live frames (only SignalR frames carry them).
      setUidChannels((prev) => {
        let next = null;
        for (const frame of batch) {
          if (!Array.isArray(frame.channels)) continue;
          const cur = (next ?? prev).get(frame.uid);
          if (cur && JSON.stringify(cur) === JSON.stringify(frame.channels)) continue;
          next ??= new Map(prev);
          next.set(frame.uid, frame.channels);
        }
        return next ?? prev;
      });

      // Mission tasking / beacons / CasEvac: coalesced refetch per batch.
      if (batch.some((f) => String(f.type ?? '').startsWith('t-x-m'))) refreshMissionsRef.current?.();
      if (batch.some((f) => isAlertType(f.type))) refreshAlertsRef.current?.();
      if (batch.some((f) => isCasevacType(f.type))) refreshCasevacsRef.current?.();
    };

    const session = startRealtime({
      onState: setConnState,
      onCot: (frame) => {
        if (!frame || !frame.uid) return;
        cotBatchRef.current.frames.push(frame);
        cotBatchRef.current.timer ??= setTimeout(flush, 400);
      },
      // COT EVENTS + AUDIT push: prepend live, keep the list bounded. Events
      // are also re-announced on window so self-contained map components
      // (zone alerts in MapDrawTools) can react without prop-drilling.
      onEvent: (e) => {
        if (!e?.id) return;
        setCotEvents((prev) => [e, ...prev].slice(0, 200));
        window.dispatchEvent(new CustomEvent('fttak:cot-event', { detail: e }));
      },
      onAudit: (a) => a?.id && setAudit((prev) => [a, ...prev].slice(0, 200)),
      // Gateway status pushes: re-announce on window so the roster GATEWAYS tab
      // refetches live (same zero-prop-drilling pattern as cot-event above).
      onGateway: () => {
        gatewayBatchRef.current.timer ??= setTimeout(() => {
          gatewayBatchRef.current.timer = null;
          window.dispatchEvent(new CustomEvent('fttak:gateways-changed'));
        }, 1000);
      },
    });
    return () => {
      clearTimeout(cotBatchRef.current.timer);
      clearTimeout(gatewayBatchRef.current.timer);
      session.stop();
    };
    // Reconnect when the signed-in user changes: the hub fixes the session's
    // RBAC channel visibility (and event/audit feeds) from the token AT
    // CONNECT — a connection opened on the login screen is anonymous and must
    // be re-established once authenticated (and dropped again on logout).
  }, [me?.username]);

  // Operator-initiated marker removal: tell the server, then drop it from the
  // local CoT board immediately (the poll would otherwise keep it for a beat).
  // Stable identity so memoized roster rows don't re-render on unrelated state.
  const handleDeleteMarker = useCallback(async (uid) => {
    const res = await deleteMarker(uid);
    if (res.ok) {
      setCot((prev) => {
        const next = new Map(prev);
        next.delete(uid);
        return next;
      });
    }
    return res;
  }, []);

  // Manage a CasEvac / alert straight from the map. Optimistically update the
  // local lists + CoT board, then refetch the authoritative list.
  const handleDeleteCasevac = useCallback(async (uid) => {
    const res = await deleteCasevac(uid);
    if (res.ok) {
      setCasevacs((prev) => prev.filter((c) => c.uid !== uid));
      setCot((prev) => {
        const next = new Map(prev);
        next.delete(uid);
        return next;
      });
    }
    refreshCasevacsRef.current?.();
    return res;
  }, []);

  const handleCancelAlert = useCallback(async (uid) => {
    const res = await cancelAlert(uid);
    if (res.ok) {
      setAlerts((prev) => prev.map((a) => (a.uid === uid ? { ...a, active: false } : a)));
    }
    refreshAlertsRef.current?.();
    return res;
  }, []);

  // Loose markers = renderable, non-presence, non-chat CoT that isn't already
  // a roster EUD. Tasking/control events (t-x-…, e.g. force-delete) are pure
  // protocol traffic — never shown in the tray or on the map.
  const markers = useMemo(() => {
    const uids = new Set(euds.map((e) => e.uid));
    return [...cot.values()]
      .filter(
        (f) =>
          !isPresenceType(f.type) &&
          !isChatType(f.type) &&
          !isTaskingType(f.type) &&
          !uids.has(f.uid)
      )
      .sort((a, b) => new Date(b.time).getTime() - new Date(a.time).getTime());
  }, [cot, euds]);

  // Combined map-hide set: mission-hidden uids ∪ channel-hidden uids. A marker
  // is channel-hidden when every channel it was last seen on is hidden; a
  // marker with no learned channel is "Unassigned" (hidden iff that is).
  const hiddenUids = useMemo(() => {
    const hidden = new Set(missionHiddenUids);
    const hiddenSet = new Set(hiddenChannels);
    if (hiddenSet.size > 0) {
      const unassignedHidden = hiddenSet.has(UNASSIGNED);
      for (const f of markers) {
        if (!f?.uid || hidden.has(f.uid)) continue;
        const learned = uidChannels.get(f.uid);
        // __ANON__ is the default broadcast lane, not an assignment — a frame
        // tagged __ANON__ + a feed/import channel (e.g. _DE26_) hides when that
        // named channel is hidden. Pure-__ANON__ frames keep the old rule.
        const named = learned?.filter((c) => c !== '__ANON__');
        const eff = named?.length > 0 ? named : learned;
        if (eff && eff.length > 0) {
          if (eff.every((c) => hiddenSet.has(c))) hidden.add(f.uid);
        } else if (unassignedHidden) {
          hidden.add(f.uid);
        }
      }
    }
    return hidden;
  }, [missionHiddenUids, hiddenChannels, uidChannels, markers]);

  // Both resolve within a tick; avoid flashing the app before we know the state.
  if (setup === undefined || me === null) {
    return null;
  }

  // First-run: hold the app behind the setup wizard until an administrator exists.
  if (setup && setup.configured === false) {
    return <SetupWizard onComplete={() => getSetupStatus().then((s) => setSetup(s ?? null))} />;
  }

  // Configured but not signed in → login.
  if (!me.authenticated) {
    return <Login onSuccess={refreshMe} />;
  }

  return (
    <ConfirmProvider>
    <BrowserRouter>
      <div className="app">
        <TopBar connState={connState} me={me} theme={theme} onToggleTheme={toggleTheme} onLogout={handleLogout} />
        <div className="app__body">
          <ErrorBoundary>
          <Routes>
            <Route
              path="/"
              element={
                isMobile ? (
                  <MobileChat
                    chat={chat}
                    members={euds}
                    connState={connState}
                    onSent={refreshChat}
                  />
                ) : (
                <Operator
                  members={euds}
                  markers={markers}
                  chat={chat}
                  cotEvents={cotEvents}
                  audit={audit}
                  connState={connState}
                  onChatSent={refreshChat}
                  onDeleteMarker={handleDeleteMarker}
                  missions={missions}
                  missionItems={missionItems}
                  missionDetails={missionDetails}
                  hiddenMissions={hiddenMissions}
                  expandedMissions={expandedMissions}
                  onToggleMissionHidden={toggleMissionHidden}
                  onToggleMissionExpanded={toggleMissionExpanded}
                  onMissionsChanged={refreshMissions}
                  hiddenUids={hiddenUids}
                  alerts={alerts}
                  casevacs={casevacs}
                  channels={channels}
                  onDeleteCasevac={handleDeleteCasevac}
                  onCancelAlert={handleCancelAlert}
                />
                )
              }
            />
            <Route path="/admin" element={<AdminLayout me={me} />}>
              <Route index element={<Dashboard />} />
              <Route path="devices" element={<Devices />} />
              <Route path="meshtastic" element={<Meshtastic />} />
              <Route path="gateways" element={<Gateways />} />
              <Route path="missions" element={<Missions />} />
              <Route path="federations" element={<Federations />} />
              <Route path="datapackages" element={<DataPackages />} />
              <Route path="import" element={<Import />} />
              <Route path="mapsources" element={<MapSources />} />
              <Route path="packages" element={<Packages />} />
              <Route path="profiles" element={<Profiles />} />
              <Route path="users" element={<Users />} />
              <Route path="access" element={<AccessControl />} />
              <Route path="dispatch" element={<Dispatch />} />
              <Route path="apikeys" element={<ApiKeys />} />
              <Route path="network" element={<Network />} />
              <Route path="offlinemaps" element={<OfflineMaps />} />
              <Route path="elevation" element={<Elevation />} />
              <Route path="security-map" element={<SecurityMap />} />
              <Route path="geofences" element={<Geofences />} />
              <Route path="alerts" element={<Alerts />} />
              <Route path="casevac" element={<Casevac />} />
              <Route path="videos" element={<Videos />} />
              <Route path="recordings" element={<VideoRecordings />} />
              <Route path="security" element={<Security />} />
              <Route path="plugins" element={<Plugins />} />
              <Route path="mediamtx" element={<MediaMtx />} />
              <Route path="mapstudio" element={<MapStudio />} />
              <Route path="plugins/:id" element={<PluginDetail />} />
              <Route path="schedules" element={<Schedules />} />
              <Route path="development" element={<Development />} />
              <Route path="logs" element={<Logs />} />
              <Route path="docs" element={<Docs />} />
              <Route path="settings" element={<Settings />} />
            </Route>
            <Route path="/wall" element={<VideoWall />} />
            <Route path="*" element={<Navigate to="/" replace />} />
          </Routes>
          </ErrorBoundary>
          {isMobile && <MobileTabBar isAdmin={me.role === 'administrator'} />}
        </div>
      </div>
    </BrowserRouter>
    </ConfirmProvider>
  );
}
