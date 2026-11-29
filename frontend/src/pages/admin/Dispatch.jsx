// Dispatch — per-device channel control. Access Control grants channels to
// USERS; this page lets an operator exclude a single EUD from a channel its
// owner otherwise holds (e.g. silence one device without touching the
// account grant every other device and the web view still route on), and
// shows live when a device re-selects a channel itself from ATAK.
//
// Channel membership here is READ from the same effective-grant computation
// as Access Control (direct ∪ group); only the per-DEVICE mute overlay is
// written, via the admin-only PUT /devices/{uid}/channels/{channel}.

import { useEffect, useMemo, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import {
  getEuds,
  getOtsEuds,
  getAllChannels,
  getTeams,
  getChannelSubscriptions,
  setDeviceChannel,
  getAudit,
} from '../../api.js';
import { isStale, relativeTime } from '../../format.js';

const subKey = (username, channel) => `${username}\n${channel}`;
const muteKey = (username, deviceUid, channel) => `${username}\n${deviceUid}\n${channel}`;
// Matches ChannelRoutingService.Anon server-side — the unscoped default
// broadcast lane, not a real created Group row.
const ChannelRoutingAnon = '__ANON__';

/** IN/OUT toggle pair for one device/channel cell — mirrors Access Control's
 * InOutToggles, but reflects/writes the DEVICE overlay, not the user grant.
 * A direction the owner holds no grant in at all is disabled, not just inert
 * (the server would silently skip it — same tolerance ATAK's own channel UI
 * relies on, round-tripping both direction rows per channel). */
function TuneToggles({ tuned, holds, busy, onToggle }) {
  return (
    <span className="io-pair">
      <button
        type="button"
        className={`matrix__toggle ${tuned.in ? 'matrix__toggle--on' : ''}`}
        onClick={() => onToggle('in')}
        disabled={busy || !holds.in}
        title={!holds.in ? 'Owner holds no IN grant on this channel'
          : tuned.in ? 'Receiving — click to exclude this device' : 'Excluded — click to let this device receive'}
      >
        IN
      </button>
      <button
        type="button"
        className={`matrix__toggle ${tuned.out ? 'matrix__toggle--on' : ''}`}
        onClick={() => onToggle('out')}
        disabled={busy || !holds.out}
        title={!holds.out ? 'Owner holds no OUT grant on this channel'
          : tuned.out ? 'Sending — click to exclude this device' : 'Excluded — click to let this device send'}
      >
        OUT
      </button>
    </span>
  );
}

export default function Dispatch() {
  const [euds, setEuds] = useState(null);
  const [ots, setOts] = useState(null);
  const [channels, setChannels] = useState([]);
  const [teams, setTeams] = useState([]);
  const [subs, setSubs] = useState(new Map()); // "user\nchannel" -> {canIn,canOut}
  const [mutes, setMutes] = useState(new Map()); // "user\ndevice\nchannel" -> {mutedIn,mutedOut}
  const [activity, setActivity] = useState([]);
  const [busyKey, setBusyKey] = useState(null);
  const [filter, setFilter] = useState('');

  const loadRoster = async () => {
    const [e, o, c, t] = await Promise.all([getEuds(true), getOtsEuds(), getAllChannels(), getTeams()]);
    if (e) setEuds(e);
    if (o) setOts(o);
    if (c) setChannels(c);
    if (t) setTeams(t);
  };

  const loadMatrix = async () => {
    const m = await getChannelSubscriptions();
    if (!m) return;
    const sMap = new Map();
    for (const s of m.subscriptions ?? []) sMap.set(subKey(s.username, s.channel), { canIn: !!s.canIn, canOut: !!s.canOut });
    setSubs(sMap);
    const mMap = new Map();
    for (const dm of m.deviceMutes ?? []) {
      mMap.set(muteKey(dm.username, dm.deviceUid, dm.channel), { mutedIn: !!dm.mutedIn, mutedOut: !!dm.mutedOut });
    }
    setMutes(mMap);
  };

  const loadActivity = async () => {
    // Both the device's own ATAK toggle and an admin Dispatch override land
    // as channel.toggle / channel.dispatch — the matched q covers both, so a
    // device resubscribing after an exclusion shows up here live.
    const a = await getAudit(40, 'channel.');
    if (a) setActivity(a.filter((r) => r.action === 'channel.toggle' || r.action === 'channel.dispatch'));
  };

  useEffect(() => {
    loadRoster();
    loadMatrix();
    loadActivity();
    const t = setInterval(() => {
      loadMatrix();
      loadActivity();
    }, 4000);
    return () => clearInterval(t);
  }, []);

  const otsByUid = useMemo(() => {
    const m = new Map();
    for (const row of ots ?? []) m.set(row.uid, row);
    return m;
  }, [ots]);

  const channelNames = channels.map((c) => c.name);

  // Effective channels a USER holds, direct ∪ group ∪ the __ANON__ routing
  // fallback — the same rule ChannelRoutingService.RefreshAsync applies
  // server-side: a direction (IN or OUT independently) with NO assigned
  // channel at all rides the unscoped __ANON__ broadcast lane instead of
  // going silent. Without modelling that here, a device whose owner holds no
  // EXPLICIT grants anywhere got no rows at all — even though it was still
  // actively routing on __ANON__ and an operator may need to exclude it from
  // exactly that lane (the backend's Holds() check already accepts __ANON__
  // on an otherwise-empty side, so the write path has supported this all
  // along — only the read/render side was missing it).
  const effectiveFor = (username) => {
    const eff = new Map();
    const orIn = (channel, canIn, canOut) => {
      const e = eff.get(channel) ?? { canIn: false, canOut: false };
      eff.set(channel, { canIn: e.canIn || !!canIn, canOut: e.canOut || !!canOut });
    };
    for (const c of channelNames) {
      const d = subs.get(subKey(username, c));
      if (d && (d.canIn || d.canOut)) orIn(c, d.canIn, d.canOut);
    }
    for (const t of teams.filter((tm) => (tm.members ?? []).includes(username))) {
      for (const g of t.channels ?? []) {
        if (g.canIn || g.canOut) orIn(g.channel, g.canIn, g.canOut);
      }
    }
    const anyIn = [...eff.values()].some((g) => g.canIn);
    const anyOut = [...eff.values()].some((g) => g.canOut);
    if (!anyIn || !anyOut) {
      orIn(ChannelRoutingAnon, !anyIn, !anyOut);
    }
    return eff;
  };

  const toggle = async (deviceUid, username, channel, dir) => {
    const key = muteKey(username, deviceUid, channel);
    const cur = mutes.get(key) ?? { mutedIn: false, mutedOut: false };
    const tunedNow = dir === 'in' ? !cur.mutedIn : !cur.mutedOut;
    setBusyKey(`${key}:${dir}`);
    const body = dir === 'in' ? { username, in: !tunedNow } : { username, out: !tunedNow };
    await setDeviceChannel(deviceUid, channel, body);
    setBusyKey(null);
    loadMatrix();
    loadActivity();
  };

  const rows = (euds ?? [])
    .map((e) => ({ eud: e, owner: otsByUid.get(e.uid) }))
    .filter(({ eud, owner }) => {
      if (!filter.trim()) return true;
      const q = filter.trim().toLowerCase();
      return (eud.callsign ?? '').toLowerCase().includes(q)
        || eud.uid.toLowerCase().includes(q)
        || (owner?.username ?? '').toLowerCase().includes(q);
    });

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Dispatch</h1>
        <div className="page-head__sub">Exclude a specific device from a channel its owner holds — live</div>
      </div>

      <Panel title="Recent channel activity">
        {activity.length === 0 ? (
          <div className="data-table__empty">No channel toggles yet.</div>
        ) : (
          <div className="dispatch-feed">
            {activity.slice(0, 12).map((a) => (
              <div className="dispatch-feed__row" key={a.id}>
                <span className={`chip ${a.action === 'channel.dispatch' ? 'chip--brand' : ''}`}>
                  {a.action === 'channel.dispatch' ? 'DISPATCH' : 'DEVICE'}
                </span>
                <span className="data-table__mono">{a.actor}</span>
                <span className="dispatch-feed__detail">{a.detail}</span>
                <span className="dispatch-feed__time">{relativeTime(a.at)}</span>
              </div>
            ))}
          </div>
        )}
      </Panel>

      <Panel
        title={`Devices · ${rows.length}`}
        actions={
          <input
            className="field__input"
            style={{ width: 220 }}
            type="search"
            placeholder="Filter callsign, uid, owner…"
            value={filter}
            onChange={(e) => setFilter(e.target.value)}
            aria-label="Filter devices"
          />
        }
      >
        {euds === null ? (
          <div className="data-table__empty">Loading…</div>
        ) : rows.length === 0 ? (
          <div className="data-table__empty">No devices have reported presence yet.</div>
        ) : (
          rows.map(({ eud, owner }) => {
            const offline = isStale(eud.lastSeen);
            const username = owner?.username;
            const eff = username ? effectiveFor(username) : new Map();
            const effChannels = [...eff.entries()].filter(([, g]) => g.canIn || g.canOut);
            return (
              <div className="acl-user" key={eud.uid}>
                <div className="acl-user__head">
                  <span className="data-table__mono acl-user__name">{eud.callsign || eud.uid}</span>
                  <span className={`chip ${offline ? 'chip--off' : 'chip--ok'}`}>
                    <span className="chip__dot" />
                    {offline ? 'OFFLINE' : 'ONLINE'}
                  </span>
                  <span className="dvr__spacer" />
                  <span className="acl-user__groups">
                    {username ? `Owner: ${username}` : 'No bound owner — tuning unavailable'}
                  </span>
                </div>
                {!username ? (
                  <div className="acl-muted" style={{ padding: '4px 0 10px' }}>
                    This device hasn&apos;t been linked to a user account (no OTS enrollment roster entry) —
                    exclusion needs an owning user to key the overlay.
                  </div>
                ) : effChannels.length === 0 ? (
                  <div className="acl-muted" style={{ padding: '4px 0 10px' }}>
                    {username} holds no channel grants.
                  </div>
                ) : (
                  <div className="acl-grants">
                    {effChannels.map(([channel, grant]) => {
                      const m = mutes.get(muteKey(username, eud.uid, channel)) ?? { mutedIn: false, mutedOut: false };
                      const tuned = {
                        in: grant.canIn && !m.mutedIn,
                        out: grant.canOut && !m.mutedOut,
                      };
                      const key = muteKey(username, eud.uid, channel);
                      return (
                        <div className="acl-grant" key={channel}>
                          <span className="acl-grant__name">{channel}</span>
                          <TuneToggles
                            tuned={tuned}
                            holds={{ in: grant.canIn, out: grant.canOut }}
                            busy={busyKey === `${key}:in` || busyKey === `${key}:out`}
                            onToggle={(dir) => toggle(eud.uid, username, channel, dir)}
                          />
                        </div>
                      );
                    })}
                  </div>
                )}
              </div>
            );
          })
        )}
      </Panel>
    </>
  );
}
