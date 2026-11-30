// Access Control — one coherent model: "People OR Groups get permissions to
// channels." Three sections:
//   1. CHANNELS — routing lanes (create/delete).
//   2. GROUPS   — sets of people; grant the group channels; members inherit.
//   3. USERS    — per-user role + direct channel grants + computed EFFECTIVE
//                 channels (direct ∪ every group they're in).
//
// Channel = lane. A→B flows only if A has OUT and B has IN on a shared channel.
// Role (administrator/operator/viewer) is web-console access only — NOT routing.

import { useEffect, useMemo, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getAllChannels,
  createChannel,
  deleteChannel,
  getChannelSubscriptions,
  setUserChannel,
  getTeams,
  createTeam,
  deleteTeam,
  addTeamMember,
  removeTeamMember,
  setTeamChannel,
  getUsers,
} from '../../api.js';

const subKey = (username, channel) => `${username}\n${channel}`;

/** Admin-first role name out of the OTS roles array ([{ name, … }]). */
const roleOf = (u) => {
  const names = (u?.roles ?? [])
    .map((r) => (typeof r === 'string' ? r : r?.name))
    .filter(Boolean);
  return names.includes('administrator') ? 'administrator' : names[0] ?? 'user';
};

/** IN/OUT toggle pair for one subscription cell. */
function InOutToggles({ grant, onToggle }) {
  const g = grant ?? { canIn: false, canOut: false };
  return (
    <span className="io-pair">
      <button
        type="button"
        className={`matrix__toggle ${g.canIn ? 'matrix__toggle--on' : ''}`}
        onClick={() => onToggle('canIn')}
        title="Receive from this channel"
      >
        IN
      </button>
      <button
        type="button"
        className={`matrix__toggle ${g.canOut ? 'matrix__toggle--on' : ''}`}
        onClick={() => onToggle('canOut')}
        title="Send into this channel"
      >
        OUT
      </button>
    </span>
  );
}

/** Searchable "+ Add member…" combobox — type-to-filter over the candidate
 * usernames, same pattern as Map Studio's region picker. A plain native
 * <select> reads fine with a handful of users but turns into an unreadable
 * scroll once the roster grows; this keeps the username visible per row
 * instead of a single-line dropdown. Own local state (open/text) so each
 * group row in the list gets an independent instance. */
function AddMemberCombo({ candidates, onAdd }) {
  const [text, setText] = useState('');
  const [open, setOpen] = useState(false);
  const q = text.trim().toLowerCase();
  const matches = q ? candidates.filter((u) => u.toLowerCase().includes(q)) : candidates;

  const pick = (username) => {
    onAdd(username);
    setText('');
    setOpen(false);
  };

  return (
    <div className="studio-combo acl-add-combo">
      <input
        className="field__input acl-add-combo__input"
        value={text}
        placeholder="+ Add member…"
        onFocus={() => setOpen(true)}
        onBlur={() => setTimeout(() => setOpen(false), 120)}
        onChange={(e) => { setText(e.target.value); setOpen(true); }}
        onKeyDown={(e) => {
          if (e.key === 'Enter' && matches[0]) { e.preventDefault(); pick(matches[0]); }
          else if (e.key === 'Escape') setOpen(false);
        }}
      />
      {open && (
        <div className="studio-combo__menu">
          {matches.length === 0 ? (
            <div className="studio-combo__empty">No matching user.</div>
          ) : (
            matches.map((u) => (
              <button
                key={u} type="button" className="studio-combo__opt"
                onMouseDown={(e) => { e.preventDefault(); pick(u); }}
              >
                {u}
              </button>
            ))
          )}
        </div>
      )}
    </div>
  );
}

export default function AccessControl() {
  const confirm = useConfirm();
  const [channels, setChannels] = useState([]);
  const [users, setUsers] = useState([]);
  const [teams, setTeams] = useState([]);
  const [subs, setSubs] = useState(new Map()); // direct grants: key -> {canIn,canOut}
  const [chForm, setChForm] = useState({ name: '', description: '' });
  const [chFeedback, setChFeedback] = useState(null);
  const [grForm, setGrForm] = useState({ name: '', description: '' });
  const [grFeedback, setGrFeedback] = useState(null);

  const loadChannels = async () => {
    const c = await getAllChannels();
    if (c) setChannels(c);
  };
  const loadTeams = async () => {
    const t = await getTeams();
    if (t) setTeams(t);
  };
  const loadSubs = async () => {
    // { subscriptions: [...], deviceMutes: [...] } — not a bare array.
    const sb = await getChannelSubscriptions();
    if (sb) {
      const map = new Map();
      for (const s of sb.subscriptions ?? []) map.set(subKey(s.username, s.channel), { canIn: !!s.canIn, canOut: !!s.canOut });
      setSubs(map);
    }
  };

  const load = async () => {
    const [c, u, t] = await Promise.all([getAllChannels(), getUsers(), getTeams()]);
    if (c) setChannels(c);
    if (u) setUsers(u);
    if (t) setTeams(t);
    loadSubs();
  };

  useEffect(() => {
    load();
  }, []);

  const channelNames = channels.map((c) => c.name);

  // ---- section 1: channels ----
  const createCh = async (e) => {
    e.preventDefault();
    setChFeedback(null);
    const res = await createChannel(chForm);
    if (res.ok) {
      setChForm({ name: '', description: '' });
      loadChannels();
    } else {
      setChFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };
  const removeCh = async (c) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete channel ${c.name}? Grants referencing it are removed.`))) return;
    await deleteChannel(c.name);
    load();
  };

  // ---- section 2: groups ----
  const createGr = async (e) => {
    e.preventDefault();
    setGrFeedback(null);
    const res = await createTeam(grForm);
    if (res.ok) {
      setGrForm({ name: '', description: '' });
      loadTeams();
    } else {
      setGrFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };
  const removeGr = async (t) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete group ${t.name}?`))) return;
    await deleteTeam(t.name);
    loadTeams();
  };
  const addMember = async (team, username) => {
    if (!username) return;
    await addTeamMember(team, username);
    loadTeams();
  };
  const dropMember = async (team, username) => {
    await removeTeamMember(team, username);
    loadTeams();
  };
  const toggleTeamChannel = async (team, channel, dir) => {
    const t = teams.find((x) => x.name === team);
    const cur = t?.channels?.find((c) => c.channel === channel) ?? { canIn: false, canOut: false };
    const next = { canIn: !!cur.canIn, canOut: !!cur.canOut, [dir]: !cur[dir] };
    await setTeamChannel(team, channel, next);
    loadTeams();
  };

  // ---- section 3: users ----
  const toggleDirect = async (username, channel, dir) => {
    const key = subKey(username, channel);
    const cur = subs.get(key) ?? { canIn: false, canOut: false };
    const next = { ...cur, [dir]: !cur[dir] };
    setSubs((prev) => new Map(prev).set(key, next)); // optimistic
    const res = await setUserChannel(username, channel, next);
    if (!res.ok) loadSubs();
  };

  const teamsOf = (username) => teams.filter((t) => (t.members ?? []).includes(username));

  // Effective = direct grants ∪ grants of every group the user is in.
  const effectiveFor = (username) => {
    const eff = new Map(); // channel -> { canIn, canOut }
    const orIn = (channel, canIn, canOut) => {
      const e = eff.get(channel) ?? { canIn: false, canOut: false };
      eff.set(channel, { canIn: e.canIn || !!canIn, canOut: e.canOut || !!canOut });
    };
    for (const c of channelNames) {
      const d = subs.get(subKey(username, c));
      if (d && (d.canIn || d.canOut)) orIn(c, d.canIn, d.canOut);
    }
    for (const t of teamsOf(username)) {
      for (const g of t.channels ?? []) {
        if (g.canIn || g.canOut) orIn(g.channel, g.canIn, g.canOut);
      }
    }
    return [...eff.entries()]
      .filter(([, g]) => g.canIn || g.canOut)
      .map(([ch, g]) => `${ch}(${[g.canIn ? 'IN' : null, g.canOut ? 'OUT' : null].filter(Boolean).join('/')})`);
  };

  const channelColumns = useMemo(
    () => [
      { key: 'name', header: 'Channel', render: (c) => <span className="data-table__mono">{c.name}</span> },
      { key: 'description', header: 'Description', render: (c) => c.description || '—' },
      {
        key: 'actions',
        header: '',
        render: (c) => (
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => removeCh(c)}>
            Delete
          </button>
        ),
      },
    ],
    // eslint-disable-next-line react-hooks/exhaustive-deps
    []
  );

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Access Control</h1>
        <div className="page-head__sub">People or groups get permissions to channels</div>
      </div>

      {/* 1. CHANNELS */}
      <Panel title={`Channels · ${channels.length}`}>
        <p className="panel__note">A lane for CoT. IN = receive from it, OUT = send into it.</p>
        <form className="form" onSubmit={createCh}>
          <Field label="Name" value={chForm.name} onChange={(v) => setChForm({ ...chForm, name: v })} placeholder="BLUE-TEAM" required />
          <Field label="Description" value={chForm.description} onChange={(v) => setChForm({ ...chForm, description: v })} placeholder="What flows through this lane" />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={!chForm.name.trim()}>Create Channel</button>
            {chFeedback && <span className="form-feedback form-feedback--error">{chFeedback.msg}</span>}
          </div>
        </form>
        <div style={{ marginTop: 18 }}>
          <DataTable columns={channelColumns} rows={channels} rowKey={(c) => c.id ?? c.name} empty="No channels defined." />
        </div>
      </Panel>

      {/* 2. GROUPS */}
      <Panel title={`Groups · ${teams.length}`}>
        <p className="panel__note">Put people in a group, then give the group channels. Members inherit.</p>
        <form className="form" onSubmit={createGr}>
          <Field label="Group name" value={grForm.name} onChange={(v) => setGrForm({ ...grForm, name: v })} placeholder="ALPHA-SQUAD" required />
          <Field label="Description" value={grForm.description} onChange={(v) => setGrForm({ ...grForm, description: v })} placeholder="Purpose of this group" />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={!grForm.name.trim()}>Create Group</button>
            {grFeedback && <span className="form-feedback form-feedback--error">{grFeedback.msg}</span>}
          </div>
        </form>

        {teams.length === 0 ? (
          <div className="data-table__empty">No groups yet.</div>
        ) : (
          teams.map((t) => {
            const members = t.members ?? [];
            const nonMembers = users.map((u) => u.username).filter((u) => !members.includes(u));
            const grantOf = (ch) => (t.channels ?? []).find((c) => c.channel === ch);
            return (
              <div className="acl-group" key={t.id ?? t.name}>
                <div className="acl-group__head">
                  <span className="acl-group__name">{t.name}</span>
                  {t.description && <span className="acl-group__desc">{t.description}</span>}
                  <span className="dvr__spacer" />
                  <button type="button" className="btn btn--ghost btn--sm" onClick={() => removeGr(t)}>Delete</button>
                </div>

                <div className="acl-sub">Members</div>
                <div className="acl-members">
                  {members.length === 0 ? (
                    <span className="acl-muted">No members.</span>
                  ) : (
                    members.map((u) => (
                      <span className="acl-chip" key={u}>
                        {u}
                        <button type="button" className="acl-chip__x" onClick={() => dropMember(t.name, u)} aria-label={`Remove ${u}`}>✕</button>
                      </span>
                    ))
                  )}
                  {nonMembers.length > 0 && (
                    <AddMemberCombo candidates={nonMembers} onAdd={(u) => addMember(t.name, u)} />
                  )}
                </div>

                <div className="acl-sub">Channel grants</div>
                {channelNames.length === 0 ? (
                  <span className="acl-muted">Create a channel first.</span>
                ) : (
                  <div className="acl-grants">
                    {channelNames.map((ch) => (
                      <div className="acl-grant" key={ch}>
                        <span className="acl-grant__name">{ch}</span>
                        <InOutToggles grant={grantOf(ch)} onToggle={(dir) => toggleTeamChannel(t.name, ch, dir)} />
                      </div>
                    ))}
                  </div>
                )}
              </div>
            );
          })
        )}
      </Panel>

      {/* 3. USERS */}
      <Panel title={`Users · ${users.length}`}>
        <p className="panel__note">
          Per-user role (web-console access) plus <b>direct</b> channel grants (overrides). Effective
          = direct ∪ the channels of every group the user is in.
        </p>
        {users.length === 0 ? (
          <div className="data-table__empty">No users.</div>
        ) : (
          users.map((u) => {
            const eff = effectiveFor(u.username);
            const inTeams = teamsOf(u.username).map((t) => t.name);
            return (
              <div className="acl-user" key={u.username}>
                <div className="acl-user__head">
                  <span className="data-table__mono acl-user__name">{u.username}</span>
                  <span className="chip chip--brand">{roleOf(u)}</span>
                  <span className="dvr__spacer" />
                  <span className="acl-user__groups">
                    {inTeams.length ? `Groups: ${inTeams.join(', ')}` : 'No groups'}
                  </span>
                </div>
                {channelNames.length > 0 && (
                  <div className="acl-grants">
                    {channelNames.map((ch) => (
                      <div className="acl-grant" key={ch}>
                        <span className="acl-grant__name">{ch}</span>
                        <InOutToggles
                          grant={subs.get(subKey(u.username, ch))}
                          onToggle={(dir) => toggleDirect(u.username, ch, dir)}
                        />
                      </div>
                    ))}
                  </div>
                )}
                <div className="acl-eff">
                  <span className="acl-eff__label">Effective</span>
                  {eff.length ? eff.join(' · ') : <span className="acl-muted">Default broadcast (__ANON__)</span>}
                </div>
              </div>
            );
          })
        )}
      </Panel>
    </>
  );
}
