// "My Devices" — per-device channel control for the operator CHANNELS panel.
// Lists the EUDs registered to the signed-in user and, per device, the channels
// its owner holds with IN/OUT toggles that DISPATCH to that specific device
// (PUT /api/devices/{uid}/channels/{channel}, the same write the admin Dispatch
// console uses). Unlike the web tuner above it (which only mutes THIS browser),
// this tunes the physical device in/out of a channel. Reuses the effective-
// channel rule from the Dispatch page (direct ∪ group ∪ the __ANON__ fallback).

import { useEffect, useMemo, useState } from 'react';
import {
  getMe, getEuds, getAllChannels, getTeams, getChannelSubscriptions, setDeviceChannel,
} from '../api.js';
import { isStale } from '../format.js';

const subKey = (u, c) => `${u}\n${c}`;
const muteKey = (u, d, c) => `${u}\n${d}\n${c}`;
const ANON = '__ANON__';

export default function MyDeviceChannels() {
  const [me, setMe] = useState(null);
  const [euds, setEuds] = useState([]);
  const [channels, setChannels] = useState([]);
  const [teams, setTeams] = useState([]);
  const [subs, setSubs] = useState(new Map()); // "user\nchannel" -> {canIn,canOut}
  const [mutes, setMutes] = useState(new Map()); // "user\ndevice\nchannel" -> {mutedIn,mutedOut}
  const [busyKey, setBusyKey] = useState(null);
  const [open, setOpen] = useState({}); // uid -> expanded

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

  useEffect(() => {
    let alive = true;
    getMe().then((m) => { if (alive) setMe(m); });
    Promise.all([getEuds(true), getAllChannels(), getTeams()]).then(([e, c, t]) => {
      if (!alive) return;
      if (Array.isArray(e)) setEuds(e);
      if (Array.isArray(c)) setChannels(c);
      if (Array.isArray(t)) setTeams(t);
    });
    loadMatrix();
    const iv = setInterval(loadMatrix, 4000);
    return () => { alive = false; clearInterval(iv); };
  }, []);

  const myName = (me?.username || '').toLowerCase();
  const myDevices = useMemo(
    () => (euds ?? []).filter((e) => myName && (e.username || '').toLowerCase() === myName),
    [euds, myName],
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
  if (myDevices.length === 0) {
    return <div className="roster__empty">No devices registered to you yet.</div>;
  }

  return (
    <div className="mydev">
      {myDevices.map((d) => {
        const eff = effectiveFor(d.username);
        const online = !isStale(d.lastSeen);
        const isOpen = open[d.uid];
        const tunedCount = [...eff.entries()].filter(([ch, g]) => {
          const mk = muteKey(d.username, d.uid, ch);
          const mute = mutes.get(mk) ?? {};
          return (g.canIn && !mute.mutedIn) || (g.canOut && !mute.mutedOut);
        }).length;
        return (
          <div key={d.uid} className="mydev__dev">
            <button type="button" className="mydev__head" onClick={() => setOpen((x) => ({ ...x, [d.uid]: !x[d.uid] }))}>
              <span className={`mydev__dot ${online ? 'mydev__dot--on' : ''}`} />
              <span className="mydev__name" title={d.uid}>{d.callsign || d.uid}</span>
              <span className="mydev__meta">{tunedCount}/{eff.size} ch</span>
              <span className="mydev__caret">{isOpen ? '▾' : '▸'}</span>
            </button>
            {isOpen && (
              <div className="mydev__chans">
                {[...eff.entries()].map(([ch, grant]) => {
                  const mk = muteKey(d.username, d.uid, ch);
                  const mute = mutes.get(mk) ?? { mutedIn: false, mutedOut: false };
                  const tunedIn = grant.canIn && !mute.mutedIn;
                  const tunedOut = grant.canOut && !mute.mutedOut;
                  return (
                    <div key={ch} className="mydev__row">
                      <span className="mydev__ch">{ch === ANON ? 'Broadcast' : ch}</span>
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
    </div>
  );
}
