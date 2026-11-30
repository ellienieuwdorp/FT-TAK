// "My Devices" — per-device channel control for the operator CHANNELS panel.
// Lists the EUDs registered to the signed-in user and, per device, the channels
// its owner holds with IN/OUT toggles that DISPATCH to that specific device
// (PUT /api/devices/{uid}/channels/{channel}, the same write the admin Dispatch
// console uses). Unlike the web tuner above it (which only mutes THIS browser),
// this tunes the physical device in/out of a channel. Reuses the effective-
// channel rule from the Dispatch page (direct ∪ group ∪ the __ANON__ fallback).

import { useEffect, useMemo, useState } from 'react';
import {
  getMe, getEuds, getOtsEuds, getAllChannels, getTeams, getChannelSubscriptions, setDeviceChannel,
  getMyChannels, setMyChannel, deleteEud,
} from '../api.js';
import { isStale } from '../format.js';
import { useConfirm } from './ConfirmDialog.jsx';

const subKey = (u, c) => `${u}\n${c}`;
const muteKey = (u, d, c) => `${u}\n${d}\n${c}`;
const ANON = '__ANON__';
const WEB_UID = 'web';

// One stable order + label shared by EVERY row (This Browser + each physical
// device): real channels A→Z (case-insensitive), the __ANON__ default lane
// always last and shown as _ANON_. The web-session row and device rows derive
// their channels from different sources (GET /channels/mine vs effectiveFor()),
// so without a shared comparator they listed the same channels in different
// orders.
const chLabel = (c) => (c === ANON ? '_ANON_' : c);
const chOrder = (a, b) => {
  if (a === ANON) return b === ANON ? 0 : 1;
  if (b === ANON) return -1;
  return a.localeCompare(b, undefined, { sensitivity: 'base' });
};

export default function MyDeviceChannels() {
  const [me, setMe] = useState(null);
  const [euds, setEuds] = useState([]);
  const [ots, setOts] = useState([]);
  const [channels, setChannels] = useState([]);
  const [teams, setTeams] = useState([]);
  const [subs, setSubs] = useState(new Map()); // "user\nchannel" -> {canIn,canOut}
  const [mutes, setMutes] = useState(new Map()); // "user\ndevice\nchannel" -> {mutedIn,mutedOut}
  const [web, setWeb] = useState(null); // getMyChannels() result for the browser session itself
  const [busyKey, setBusyKey] = useState(null);
  const [open, setOpen] = useState({}); // uid -> expanded
  const [menu, setMenu] = useState(null); // { d, x, y } — right-click device menu
  const confirm = useConfirm();

  const loadMatrix = async () => {
    const m = await getChannelSubscriptions();
    if (!m) return;
    const s = new Map();
    for (const x of m.subscriptions ?? []) s.set(subKey(x.username, x.channel), { canIn: !!x.canIn, canOut: !!x.canOut });
    setSubs(s);
    const mm = new Map();
    for (const dm of m.deviceMutes ?? []) mm.set(muteKey(dm.username, dm.deviceUid, dm.channel), { mutedIn: !!dm.mutedIn, mutedOut: !!dm.mutedOut });
    setMutes(mm);
  };

  const loadWeb = async () => {
    const d = await getMyChannels();
    if (d) setWeb(d);
  };

  // The device roster (presence EUDs + their OTS ownership) changes as devices
  // connect/disconnect, so it has to be POLLED — fetching it only on mount meant
  // a newly-connected device never showed up in this list until a tab switch.
  const loadRoster = async () => {
    const [e, o] = await Promise.all([getEuds(true), getOtsEuds()]);
    if (Array.isArray(e)) setEuds(e);
    if (Array.isArray(o)) setOts(o);
  };

  // Right-click a device → delete it (auto-revokes its cert + drops its session).
  const removeDevice = async (d) => {
    setMenu(null);
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete device "${d.callsign || d.uid}"?\nThis revokes its certificate and drops its connection — it can't reconnect until re-enrolled.`))) return;
    const res = await deleteEud(d.uid);
    // eslint-disable-next-line no-alert
    if (!res.ok) { window.alert(res.body?.error || 'Could not delete this device (not permitted).'); return; }
    loadRoster();
  };

  // Close the right-click menu on any outside click / Escape.
  useEffect(() => {
    if (!menu) return undefined;
    const close = () => setMenu(null);
    const onKey = (e) => { if (e.key === 'Escape') setMenu(null); };
    window.addEventListener('click', close);
    window.addEventListener('keydown', onKey);
    return () => { window.removeEventListener('click', close); window.removeEventListener('keydown', onKey); };
  }, [menu]);

  useEffect(() => {
    let alive = true;
    getMe().then((m) => { if (alive) setMe(m); });
    // Channels + teams are admin config (rarely change) — fetch once.
    Promise.all([getAllChannels(), getTeams()]).then(([c, t]) => {
      if (!alive) return;
      if (Array.isArray(c)) setChannels(c);
      if (Array.isArray(t)) setTeams(t);
    });
    loadRoster();
    loadMatrix();
    loadWeb();
    // Poll the roster alongside the mute matrix so new devices appear live.
    const iv = setInterval(() => { loadRoster(); loadMatrix(); loadWeb(); }, 4000);
    return () => { alive = false; clearInterval(iv); };
  }, []);

  // The browser session uses the self-service web tuner (PUT /channels/mine),
  // not the admin dispatch write — same mechanism as the tuner above this list.
  const toggleWeb = async (channel, dir) => {
    const row = (web?.channels ?? []).find((c) => c.channel === channel);
    const tunedNow = dir === 'in' ? !!(row?.canIn && !row?.mutedIn) : !!(row?.canOut && !row?.mutedOut);
    const key = `${WEB_UID}:${channel}:${dir}`;
    setBusyKey(key);
    await setMyChannel(channel, dir === 'in' ? { in: !tunedNow } : { out: !tunedNow });
    await loadWeb();
    setBusyKey(null);
  };

  const myName = (me?.username || '').toLowerCase();
  // Presence rows (getEuds) carry no ownership — join against the OTS-compat
  // roster (getOtsEuds), which binds StoredEud.Username, same as Dispatch does.
  const otsByUid = useMemo(() => {
    const m = new Map();
    for (const row of ots ?? []) m.set(row.uid, row);
    return m;
  }, [ots]);
  const myDevices = useMemo(
    () => (euds ?? [])
      .map((e) => ({ ...e, username: otsByUid.get(e.uid)?.username }))
      .filter((e) => myName && (e.username || '').toLowerCase() === myName),
    [euds, otsByUid, myName],
  );

  const channelNames = channels.map((c) => c.name);

  // Same rule as ChannelRoutingService / the Dispatch page: direct subs ∪ group
  // channels ∪ the __ANON__ fallback for a direction with no explicit grant.
  const effectiveFor = (username) => {
    const eff = new Map();
    const add = (channel, canIn, canOut) => {
      const e = eff.get(channel) ?? { canIn: false, canOut: false };
      eff.set(channel, { canIn: e.canIn || !!canIn, canOut: e.canOut || !!canOut });
    };
    for (const c of channelNames) {
      const d = subs.get(subKey(username, c));
      if (d && (d.canIn || d.canOut)) add(c, d.canIn, d.canOut);
    }
    for (const t of teams.filter((tm) => (tm.members ?? []).includes(username))) {
      for (const g of t.channels ?? []) if (g.canIn || g.canOut) add(g.channel, g.canIn, g.canOut);
    }
    const anyIn = [...eff.values()].some((g) => g.canIn);
    const anyOut = [...eff.values()].some((g) => g.canOut);
    if (!anyIn || !anyOut) add(ANON, !anyIn, !anyOut);
    return eff;
  };

  const toggle = async (uid, username, channel, dir) => {
    const key = muteKey(username, uid, channel);
    const cur = mutes.get(key) ?? { mutedIn: false, mutedOut: false };
    const tunedNow = dir === 'in' ? !cur.mutedIn : !cur.mutedOut;
    setBusyKey(`${key}:${dir}`);
    const body = dir === 'in' ? { username, in: !tunedNow } : { username, out: !tunedNow };
    await setDeviceChannel(uid, channel, body);
    setBusyKey(null);
    loadMatrix();
  };

  if (me && !myName) return <div className="roster__empty">Sign in to control your devices.</div>;

  return (
    <div className="mydev">
      {web && (
        <div className="mydev__dev">
          {(() => {
            const rows = [...(web.channels ?? [])].sort((a, b) => chOrder(a.channel, b.channel));
            const isOpen = open[WEB_UID];
            const tunedCount = rows.filter((c) => (c.canIn && !c.mutedIn) || (c.canOut && !c.mutedOut)).length;
            return (
              <>
                <button type="button" className="mydev__head" onClick={() => setOpen((x) => ({ ...x, [WEB_UID]: !x[WEB_UID] }))}>
                  <span className="mydev__dot mydev__dot--on" />
                  <span className="mydev__name" title="This browser's session">This Browser</span>
                  <span className="mydev__meta">{tunedCount}/{rows.length} ch</span>
                  <span className="mydev__caret">{isOpen ? '▾' : '▸'}</span>
                </button>
                {isOpen && (
                  <div className="mydev__chans">
                    {rows.map((c) => {
                      const tunedIn = c.canIn && !c.mutedIn;
                      const tunedOut = c.canOut && !c.mutedOut;
                      return (
                        <div key={c.channel} className="mydev__row">
                          <span className="mydev__ch">{chLabel(c.channel)}</span>
                          <span style={{ flex: 1 }} />
                          <button
                            type="button"
                            className={`matrix__toggle ${tunedIn ? 'matrix__toggle--on' : ''}`}
                            disabled={!c.canIn || busyKey === `${WEB_UID}:${c.channel}:in`}
                            onClick={() => toggleWeb(c.channel, 'in')}
                            title={!c.canIn ? 'No receive grant on this channel'
                              : tunedIn ? 'Receiving — click to tune this browser OUT'
                                : 'Tuned out — click to let this browser receive'}
                          >IN</button>
                          <button
                            type="button"
                            className={`matrix__toggle ${tunedOut ? 'matrix__toggle--on' : ''}`}
                            disabled={!c.canOut || busyKey === `${WEB_UID}:${c.channel}:out`}
                            onClick={() => toggleWeb(c.channel, 'out')}
                            title={!c.canOut ? 'No send grant on this channel'
                              : tunedOut ? 'Sending — click to tune this browser OUT'
                                : 'Tuned out — click to let this browser send'}
                          >OUT</button>
                        </div>
                      );
                    })}
                  </div>
                )}
              </>
            );
          })()}
        </div>
      )}
      {myDevices.length === 0 ? (
        <div className="roster__empty" style={{ padding: '8px 10px' }}>No other devices registered to you yet.</div>
      ) : myDevices.map((d) => {
        const eff = effectiveFor(d.username);
        const online = !isStale(d.lastSeen);
        const isOpen = open[d.uid];
        const tunedCount = [...eff.entries()].filter(([ch, g]) => {
          const mk = muteKey(d.username, d.uid, ch);
          const mute = mutes.get(mk) ?? {};
          return (g.canIn && !mute.mutedIn) || (g.canOut && !mute.mutedOut);
        }).length;
        return (
          <div
            key={d.uid}
            className="mydev__dev"
            onContextMenu={(e) => { e.preventDefault(); e.stopPropagation(); setMenu({ d, x: e.clientX, y: e.clientY }); }}
          >
            <button type="button" className="mydev__head" onClick={() => setOpen((x) => ({ ...x, [d.uid]: !x[d.uid] }))}>
              <span className={`mydev__dot ${online ? 'mydev__dot--on' : ''}`} />
              <span className="mydev__name" title={d.uid}>{d.callsign || d.uid}</span>
              <span className="mydev__meta">{tunedCount}/{eff.size} ch</span>
              <span className="mydev__caret">{isOpen ? '▾' : '▸'}</span>
            </button>
            {isOpen && (
              <div className="mydev__chans">
                {[...eff.entries()].sort(([a], [b]) => chOrder(a, b)).map(([ch, grant]) => {
                  const mk = muteKey(d.username, d.uid, ch);
                  const mute = mutes.get(mk) ?? { mutedIn: false, mutedOut: false };
                  const tunedIn = grant.canIn && !mute.mutedIn;
                  const tunedOut = grant.canOut && !mute.mutedOut;
                  return (
                    <div key={ch} className="mydev__row">
                      <span className="mydev__ch">{chLabel(ch)}</span>
                      <span style={{ flex: 1 }} />
                      <button
                        type="button"
                        className={`matrix__toggle ${tunedIn ? 'matrix__toggle--on' : ''}`}
                        disabled={!grant.canIn || busyKey === `${mk}:in`}
                        onClick={() => toggle(d.uid, d.username, ch, 'in')}
                        title={!grant.canIn ? 'Owner holds no receive grant'
                          : tunedIn ? 'Receiving — click to tune this device OUT'
                            : 'Tuned out — click to let this device receive'}
                      >IN</button>
                      <button
                        type="button"
                        className={`matrix__toggle ${tunedOut ? 'matrix__toggle--on' : ''}`}
                        disabled={!grant.canOut || busyKey === `${mk}:out`}
                        onClick={() => toggle(d.uid, d.username, ch, 'out')}
                        title={!grant.canOut ? 'Owner holds no send grant'
                          : tunedOut ? 'Sending — click to tune this device OUT'
                            : 'Tuned out — click to let this device send'}
                      >OUT</button>
                    </div>
                  );
                })}
              </div>
            )}
          </div>
        );
      })}
      {menu && (
        <div
          className="map-menu"
          style={{ position: 'fixed', left: menu.x, top: menu.y, zIndex: 80 }}
          onClick={(e) => e.stopPropagation()}
          onContextMenu={(e) => e.preventDefault()}
        >
          <div className="map-menu__head">{menu.d.callsign || menu.d.uid}</div>
          <button type="button" className="map-menu__item" onClick={() => { navigator.clipboard?.writeText(menu.d.uid); setMenu(null); }}>
            ⧉ Copy UID
          </button>
          <button type="button" className="map-menu__item map-menu__item--danger" onClick={() => removeDevice(menu.d)}>
            🗑 Delete device
          </button>
        </div>
      )}
    </div>
  );
}
