// Security Map: the user → EUD → certificate accountability overview,
// navigable from every side. Three pivots — By User (accounts with their
// devices + never-used certs, plus the Unowned section), By EUD (one row per
// device), By Certificate (one row per issued cert) — with cross-links:
// every username / EUD uid / cert serial jumps to its pivot, scrolls there
// and briefly highlights the entity. Deep links arrive via the URL hash
// (#user=… / #eud=… / #cert=…, e.g. from the Devices page). Summary tiles
// double as filters (unowned EUDs, unbound certs, revoked-not-expired).
// Row actions: revoke / restore / delete certs, delete EUDs.
//
//   GET    /api/users               (OTS shape)    — accounts
//   GET    /api/eud                 (OTS shape)    — EUDs with owner usernames
//   GET    /api/certs               (native shape) — certs with username/eudUid
//   POST   /api/certs/{serial}/revoke | /unrevoke
//   DELETE /api/certs/{serial}      (409 { error } while the cert is active)
//   DELETE /api/eud?uid=…

import { useEffect, useMemo, useState } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import StatTile from '../../components/StatTile.jsx';
import CertChip, { bestCert, serialTail } from '../../components/CertChip.jsx';
import {
  getUsers,
  getOtsEuds,
  getCerts,
  revokeCert,
  unrevokeCert,
  revokeCerts,
  unrevokeCerts,
  deleteCert,
  deleteEud,
} from '../../api.js';
import { dateTime, relativeTime } from '../../format.js';

const VIEWS = [
  { key: 'user', label: 'By User' },
  { key: 'eud', label: 'By EUD' },
  { key: 'cert', label: 'By Certificate' },
];

const FILTER_LABELS = {
  unowned: 'unowned only',
  unbound: 'unbound only',
  revoked: 'revoked · not expired',
};

/** Admin-first role name out of the OTS roles array ([{ name, … }]). */
function roleOf(u) {
  const names = (u.roles ?? [])
    .map((r) => (typeof r === 'string' ? r : r?.name))
    .filter(Boolean);
  return names.includes('administrator') ? 'administrator' : names[0] ?? 'user';
}

/** DOM id of an entity's pivot anchor (user panel / eud row / cert row). */
const domId = (type, id) => `sm-${type}-${id}`;

const isExpired = (c) => (c.notAfter ? new Date(c.notAfter).getTime() <= Date.now() : false);

export default function SecurityMap() {
  const [users, setUsers] = useState(null);
  const [otsEuds, setOtsEuds] = useState(null);
  const [certs, setCerts] = useState(null);
  const [view, setView] = useState('user');
  const [q, setQ] = useState(''); // free-text search over callsign/uid/user/serial/CN
  const [filter, setFilter] = useState(null); // 'unowned' | 'unbound' | 'revoked'
  const [certSel, setCertSel] = useState(() => new Set()); // serials ticked for mass revoke
  const [focus, setFocus] = useState(null); // { type, id, n } — transient highlight
  const location = useLocation();
  const navigate = useNavigate();

  const load = async () => {
    const [u, e, c] = await Promise.all([getUsers(), getOtsEuds(), getCerts()]);
    if (u) setUsers(u);
    if (e) setOtsEuds(e);
    if (c) setCerts(c.issued ?? []);
  };

  useEffect(() => {
    load();
  }, []);

  // Deep links: #user=… / #eud=… / #cert=… select the pivot + entity. The
  // hash is consumed (replaced away) so re-clicking the same link re-triggers.
  useEffect(() => {
    const m = /^#(user|eud|cert)=(.*)$/.exec(location.hash || '');
    if (!m) return;
    setView(m[1]);
    setFilter(null);
    setFocus({ type: m[1], id: decodeURIComponent(m[2]), n: Date.now() });
    navigate(location.pathname + location.search, { replace: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [location.hash]);

  // Scroll to + briefly highlight the focused entity once it is rendered
  // (data deps re-run this until the anchor exists; the highlight then fades).
  useEffect(() => {
    if (!focus) return undefined;
    const el = document.getElementById(domId(focus.type, focus.id));
    if (el) el.scrollIntoView({ behavior: 'smooth', block: 'center' });
    const t = setTimeout(() => setFocus(null), 2800);
    return () => clearTimeout(t);
  }, [focus, view, users, otsEuds, certs]);

  /** Cross-link: switch to an entity's pivot, scroll there, highlight it. */
  const focusEntity = (type, id) => {
    setView(type);
    setFilter(null);
    setFocus({ type, id, n: Date.now() });
  };

  const switchView = (v) => {
    setView(v);
    setFilter(null);
    setFocus(null);
  };

  const switchTo = (v, f) => {
    setView(v);
    setFilter(f);
    setFocus(null);
  };

  // ---- joins -----------------------------------------------------------

  /** EUDs grouped by owner username (unowned rows excluded). */
  const eudsByUser = useMemo(() => {
    const s = q.trim().toLowerCase();
    const hit = (e) => !s || (e.username ?? '').toLowerCase().includes(s)
      || [e.callsign, e.uid, e.team, e.device, e.platform].some((v) => String(v ?? '').toLowerCase().includes(s));
    const m = new Map();
    for (const e of otsEuds ?? []) {
      if (!e.username || !hit(e)) continue;
      const list = m.get(e.username);
      if (list) list.push(e);
      else m.set(e.username, [e]);
    }
    return m;
  }, [otsEuds, q]);

  /** Certs bound to an EUD, keyed by eudUid. */
  const certsByEud = useMemo(() => {
    const m = new Map();
    for (const c of certs ?? []) {
      if (!c.eudUid) continue;
      const list = m.get(c.eudUid);
      if (list) list.push(c);
      else m.set(c.eudUid, [c]);
    }
    return m;
  }, [certs]);

  const unownedEuds = useMemo(
    () => (otsEuds ? otsEuds.filter((e) => !e.username) : null),
    [otsEuds]
  );
  const unownedCerts = useMemo(
    () => (certs ? certs.filter((c) => !c.username) : null),
    [certs]
  );
  const unboundCerts = useMemo(
    () => (certs ? certs.filter((c) => !c.eudUid) : null),
    [certs]
  );
  const revokedLive = useMemo(
    () => (certs ? certs.filter((c) => c.revoked && !isExpired(c)) : null),
    [certs]
  );

  /** Pivot rows after the tile filters. */
  const eudRows = useMemo(() => {
    if (!otsEuds) return null;
    let rows = filter === 'unowned' ? otsEuds.filter((e) => !e.username) : otsEuds;
    const s = q.trim().toLowerCase();
    if (s) rows = rows.filter((e) => [e.callsign, e.uid, e.username, e.team, e.device, e.platform]
      .some((v) => String(v ?? '').toLowerCase().includes(s)));
    return rows;
  }, [otsEuds, filter, q]);
  const certRows = useMemo(() => {
    if (!certs) return null;
    let rows = certs;
    if (filter === 'unbound') rows = certs.filter((c) => !c.eudUid);
    else if (filter === 'revoked') rows = certs.filter((c) => c.revoked && !isExpired(c));
    const s = q.trim().toLowerCase();
    if (s) rows = rows.filter((c) => [c.commonName, c.serialNumber, c.username, c.eudUid]
      .some((v) => String(v ?? '').toLowerCase().includes(s)));
    return rows;
  }, [certs, filter, q]);

  // ---- actions (mirror CertificatesPanel's revoke UX) --------------------

  const toggleRevoke = async (c) => {
    if (!c.revoked
      // eslint-disable-next-line no-alert
      && !window.confirm(`Revoke ${c.commonName}? This drops its live connection and blocks reconnection.`)) {
      return;
    }
    const res = await (c.revoked ? unrevokeCert : revokeCert)(c.serialNumber);
    if (res.ok) {
      const dropped = res.body?.connectionsDropped;
      if (!c.revoked && dropped > 0) {
        // eslint-disable-next-line no-alert
        window.alert(`Revoked — dropped ${dropped} live connection${dropped === 1 ? '' : 's'}.`);
      }
      load();
    } else {
      // eslint-disable-next-line no-alert
      window.alert(res.body?.error || 'Action failed.');
    }
  };

  const bulkRevoke = async () => {
    const serials = [...certSel];
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Revoke ${serials.length} certificate${serials.length === 1 ? '' : 's'}? This drops their live connections and blocks reconnection.`)) return;
    const res = await revokeCerts(serials);
    if (res.ok) {
      const dropped = res.body?.connectionsDropped ?? 0;
      // eslint-disable-next-line no-alert
      window.alert(`Revoked ${res.body?.revoked ?? serials.length} — dropped ${dropped} live connection${dropped === 1 ? '' : 's'}.`);
      setCertSel(new Set());
      load();
    } else {
      // eslint-disable-next-line no-alert
      window.alert(res.body?.error || 'Mass revoke failed.');
    }
  };

  const bulkRestore = async () => {
    const res = await unrevokeCerts([...certSel]);
    if (res.ok) { setCertSel(new Set()); load(); }
    // eslint-disable-next-line no-alert
    else window.alert(res.body?.error || 'Mass restore failed.');
  };

  const removeCert = async (c) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Delete certificate ${c.commonName} (${serialTail(c.serialNumber)}) from the ledger? This cannot be undone.`)) {
      return;
    }
    const res = await deleteCert(c.serialNumber);
    if (res.ok) load();
    // eslint-disable-next-line no-alert
    else window.alert(res.body?.error || 'Delete failed.');
  };

  const removeEud = async (e) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Remove ${e.callsign || e.uid} from the roster? Revoke its certificate too to block reconnection.`)) {
      return;
    }
    const res = await deleteEud(e.uid);
    if (!res.ok) {
      // eslint-disable-next-line no-alert
      window.alert(res.body?.error || 'Delete failed.');
    }
    load();
  };

  // ---- cross-link renderers ----------------------------------------------

  const userLink = (username) => (username ? (
    <button type="button" className="xlink" onClick={() => focusEntity('user', username)}>
      <span className="data-table__mono">{username}</span>
    </button>
  ) : '—');

  const eudLink = (uid, label) => (
    <button type="button" className="xlink" onClick={() => focusEntity('eud', uid)}>
      <span className="data-table__mono">{label ?? uid}</span>
    </button>
  );

  const serialLink = (c) => (
    <button type="button" className="xlink" onClick={() => focusEntity('cert', c.serialNumber)}>
      <span className="data-table__mono">{serialTail(c.serialNumber)}</span>
    </button>
  );

  const certChipLink = (cert) => (cert ? (
    <button type="button" className="xlink xlink--chip" onClick={() => focusEntity('cert', cert.serialNumber)}>
      <CertChip cert={cert} />
    </button>
  ) : (
    <CertChip cert={null} />
  ));

  // ---- shared column pieces -----------------------------------------------

  const statusChip = (e) => {
    const on = e.last_status === 'Connected';
    return (
      <span className={`chip ${on ? 'chip--ok' : 'chip--off'}`}>
        <span className="chip__dot" />
        {on ? 'CONNECTED' : 'DISCONNECTED'}
      </span>
    );
  };

  const eudActionsCol = {
    key: 'actions',
    header: '',
    render: (e) => (
      <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
        <button type="button" className="btn btn--ghost btn--sm" onClick={() => removeEud(e)}>
          Delete
        </button>
      </div>
    ),
  };

  const certActionsCol = {
    key: 'actions',
    header: '',
    render: (c) => {
      const deletable = c.revoked || isExpired(c);
      return (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => toggleRevoke(c)}>
            {c.revoked ? 'Restore' : 'Revoke'}
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            disabled={!deletable}
            title={deletable
              ? 'Delete this certificate from the ledger'
              : 'Certificate is still active — revoke it before deleting'}
            onClick={() => removeCert(c)}
          >
            Delete
          </button>
        </div>
      );
    },
  };

  /** EUD columns for the per-user / unowned tables (uid + callsign cross-link). */
  const eudSubCols = [
    {
      key: 'callsign',
      header: 'Callsign',
      render: (e) => (e.callsign ? eudLink(e.uid, e.callsign) : '—'),
    },
    { key: 'uid', header: 'UID', render: (e) => eudLink(e.uid) },
    { key: 'platform', header: 'Platform', render: (e) => e.platform || '—' },
    { key: 'status', header: 'Status', render: statusChip },
    {
      key: 'ip',
      header: 'IP',
      render: (e) => <span className="data-table__mono">{e.last_ip ?? '—'}</span>,
    },
    { key: 'seen', header: 'Last Seen', render: (e) => relativeTime(e.last_event_time) },
    {
      key: 'cert',
      header: 'Certificate',
      render: (e) => certChipLink(bestCert(certsByEud.get(e.uid))),
    },
    eudActionsCol,
  ];

  /** Cert columns for the small lists (never-used / unowned). */
  const certSubCols = ({ withDevice = false, withBinding = false } = {}) => [
    {
      key: 'commonName',
      header: 'Common Name',
      render: (c) => <span className="data-table__mono">{c.commonName || '—'}</span>,
    },
    ...(withDevice
      ? [{
          key: 'device',
          header: 'Device',
          render: (c) => (c.eudUid ? eudLink(c.eudUid) : '—'),
        }]
      : []),
    { key: 'serial', header: 'Serial', render: (c) => serialLink(c) },
    { key: 'issuedAt', header: 'Issued', render: (c) => dateTime(c.issuedAt) },
    { key: 'notAfter', header: 'Expires', render: (c) => dateTime(c.notAfter) },
    { key: 'status', header: 'Status', render: (c) => <CertChip cert={c} /> },
    ...(withBinding
      ? [{
          key: 'binding',
          header: 'Binding',
          render: () => <span className="chip chip--warn">issued, never used</span>,
        }]
      : []),
    certActionsCol,
  ];

  // ---- pivot views ---------------------------------------------------------

  const renderByUser = () => (
    <>
      {(users ?? []).map((u) => {
        const myEuds = eudsByUser.get(u.username) ?? [];
        const neverUsed = (certs ?? []).filter((c) => c.username === u.username && !c.eudUid);
        const focused = focus?.type === 'user' && focus.id === u.username;
        return (
          <Panel
            key={u.username}
            id={domId('user', u.username)}
            className={focused ? 'panel--focus' : ''}
            title={u.username}
            actions={
              <>
                <span
                  style={{ fontSize: 11, color: 'var(--ink-muted)' }}
                  title={`Last login IP: ${u.last_login_ip ?? '—'}`}
                >
                  Login IP <span className="data-table__mono">{u.current_login_ip ?? '—'}</span>
                </span>
                <span className="chip chip--brand">{roleOf(u)}</span>
                <span className={`chip ${u.active ? 'chip--ok' : 'chip--off'}`}>
                  {u.active ? 'active' : 'disabled'}
                </span>
              </>
            }
          >
            {myEuds.length > 0 ? (
              <DataTable columns={eudSubCols} rows={myEuds} rowKey={(e) => e.uid} />
            ) : (
              <p className="note">No EUDs enrolled for this user.</p>
            )}
            {neverUsed.length > 0 && (
              <div style={{ marginTop: 14 }}>
                <p className="note" style={{ marginBottom: 6 }}>
                  Certificates issued to {u.username} with no device binding:
                </p>
                <DataTable
                  columns={certSubCols({ withBinding: true })}
                  rows={neverUsed}
                  rowKey={(c) => c.serialNumber}
                />
              </div>
            )}
          </Panel>
        );
      })}
      {users && users.length === 0 && (
        <Panel title="Users">
          <p className="note">No accounts yet.</p>
        </Panel>
      )}

      <Panel className="panel--warn" title="Unowned · no user accountability">
        <p className="note" style={{ marginBottom: 12 }}>
          Devices and certificates with no owning account — each one can reach the server
          without tracing back to a person. Revoke or delete anything you cannot account for.
        </p>
        {(unownedEuds?.length ?? 0) > 0 && (
          <DataTable columns={eudSubCols} rows={unownedEuds} rowKey={(e) => e.uid} />
        )}
        {(unownedCerts?.length ?? 0) > 0 && (
          <div style={{ marginTop: (unownedEuds?.length ?? 0) > 0 ? 14 : 0 }}>
            <p className="note" style={{ marginBottom: 6 }}>
              Certificates with a common name only (no account):
            </p>
            <DataTable
              columns={certSubCols({ withDevice: true })}
              rows={unownedCerts}
              rowKey={(c) => c.serialNumber}
            />
          </div>
        )}
        {(unownedEuds?.length ?? 0) === 0 && (unownedCerts?.length ?? 0) === 0 && (
          <p className="note">Nothing unowned — every device and certificate maps to a user.</p>
        )}
      </Panel>
    </>
  );

  const renderByEud = () => {
    const columns = [
      {
        key: 'callsign',
        header: 'Callsign',
        render: (e) => <span className="data-table__mono">{e.callsign || '—'}</span>,
      },
      {
        key: 'uid',
        header: 'UID',
        render: (e) => <span className="data-table__mono">{e.uid}</span>,
      },
      {
        key: 'platform',
        header: 'Platform / Device',
        render: (e) => {
          const device = [e.device, e.os].filter(Boolean).join(' · ');
          const p = e.platform || '—';
          return device ? `${p} · ${device}` : p;
        },
      },
      { key: 'status', header: 'Status', render: statusChip },
      {
        key: 'ip',
        header: 'IP',
        render: (e) => <span className="data-table__mono">{e.last_ip ?? '—'}</span>,
      },
      { key: 'owner', header: 'Owner', render: (e) => userLink(e.username) },
      {
        key: 'cert',
        header: 'Certificate',
        render: (e) => certChipLink(bestCert(certsByEud.get(e.uid))),
      },
      { key: 'seen', header: 'Last Seen', render: (e) => relativeTime(e.last_event_time) },
      eudActionsCol,
    ];
    return (
      <Panel title={`EUDs · ${eudRows?.length ?? 0}`}>
        <DataTable
          columns={columns}
          rows={eudRows}
          rowKey={(e) => e.uid}
          rowId={(e) => domId('eud', e.uid)}
          rowClassName={(e) => [
            !e.username ? 'data-table__row--warn' : '',
            focus?.type === 'eud' && focus.id === e.uid ? 'data-table__row--focus' : '',
          ].filter(Boolean).join(' ')}
          empty={filter ? 'Nothing matches this filter.' : 'No EUDs enrolled yet.'}
        />
      </Panel>
    );
  };

  const renderByCert = () => {
    const list = certRows ?? [];
    const allSel = list.length > 0 && list.every((c) => certSel.has(c.serialNumber));
    const someSel = certSel.size > 0 && !allSel;
    const toggleOne = (serial) => setCertSel((prev) => {
      const next = new Set(prev);
      if (next.has(serial)) next.delete(serial); else next.add(serial);
      return next;
    });
    const toggleAll = () => setCertSel(allSel ? new Set() : new Set(list.map((c) => c.serialNumber)));

    const columns = [
      {
        key: 'select',
        header: (
          <input
            type="checkbox"
            checked={allSel}
            ref={(el) => { if (el) el.indeterminate = someSel; }}
            onChange={toggleAll}
            aria-label="Select all certificates"
          />
        ),
        render: (c) => (
          <input
            type="checkbox"
            checked={certSel.has(c.serialNumber)}
            onChange={() => toggleOne(c.serialNumber)}
            aria-label={`Select ${c.commonName}`}
          />
        ),
      },
      {
        key: 'commonName',
        header: 'Common Name',
        render: (c) => <span className="data-table__mono">{c.commonName || '—'}</span>,
      },
      {
        key: 'serial',
        header: 'Serial',
        render: (c) => <span className="data-table__mono">{serialTail(c.serialNumber)}</span>,
      },
      { key: 'issuedAt', header: 'Issued', render: (c) => dateTime(c.issuedAt) },
      { key: 'notAfter', header: 'Expires', render: (c) => dateTime(c.notAfter) },
      {
        key: 'revokedAt',
        header: 'Revoked',
        render: (c) => (c.revokedAt ? dateTime(c.revokedAt) : '—'),
      },
      { key: 'status', header: 'Status', render: (c) => <CertChip cert={c} /> },
      { key: 'user', header: 'User', render: (c) => userLink(c.username) },
      {
        key: 'eud',
        header: 'EUD',
        render: (c) => (c.eudUid
          ? eudLink(c.eudUid)
          : <span className="chip chip--warn">unbound</span>),
      },
      certActionsCol,
    ];
    return (
      <Panel title={`Certificates · ${certRows?.length ?? 0}`}>
        {certSel.size > 0 && (
          <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', marginBottom: 10 }}>
            <span className="page-head__sub">{certSel.size} selected</span>
            <button type="button" className="btn btn--sm" onClick={bulkRevoke}>Revoke selected</button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={bulkRestore}>Restore selected</button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setCertSel(new Set())}>Clear</button>
          </div>
        )}
        <DataTable
          columns={columns}
          rows={certRows}
          rowKey={(c) => c.serialNumber}
          rowId={(c) => domId('cert', c.serialNumber)}
          rowClassName={(c) => [
            !c.username ? 'data-table__row--warn' : '',
            focus?.type === 'cert' && focus.id === c.serialNumber ? 'data-table__row--focus' : '',
          ].filter(Boolean).join(' ')}
          empty={filter ? 'Nothing matches this filter.' : 'No certificates issued yet.'}
        />
      </Panel>
    );
  };

  // ---- page -----------------------------------------------------------------

  const count = (arr) => (arr == null ? '—' : arr.length);

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Security Map</h1>
        <div className="page-head__sub">User → EUD → certificate accountability</div>
        <input
          className="field__input"
          style={{ maxWidth: 300, marginTop: 8 }}
          value={q}
          onChange={(e) => setQ(e.target.value)}
          placeholder="Search callsign, UID, user, serial, CN…"
          aria-label="Search devices and certificates"
        />
      </div>

      <div className="stat-grid">
        <StatTile
          label="Users"
          value={count(users)}
          hint="accounts"
          onClick={() => switchView('user')}
          active={view === 'user' && !filter}
        />
        <StatTile
          label="EUDs"
          value={count(otsEuds)}
          hint="enrolled devices"
          onClick={() => switchView('eud')}
          active={view === 'eud' && !filter}
        />
        <StatTile
          label="Certificates"
          value={count(certs)}
          hint="issued"
          onClick={() => switchView('cert')}
          active={view === 'cert' && !filter}
        />
        <StatTile
          label="Unowned EUDs"
          value={count(unownedEuds)}
          hint="no user bound"
          onClick={() => switchTo('eud', 'unowned')}
          active={view === 'eud' && filter === 'unowned'}
        />
        <StatTile
          label="Unbound Certs"
          value={count(unboundCerts)}
          hint="never used by a device"
          onClick={() => switchTo('cert', 'unbound')}
          active={view === 'cert' && filter === 'unbound'}
        />
        <StatTile
          label="Revoked Live"
          value={count(revokedLive)}
          hint="revoked, not yet expired"
          onClick={() => switchTo('cert', 'revoked')}
          active={view === 'cert' && filter === 'revoked'}
        />
      </div>

      <div style={{ display: 'flex', alignItems: 'center', gap: 12, margin: '0 0 16px' }}>
        <div className="view-switch" role="tablist" aria-label="Pivot">
          {VIEWS.map((v) => (
            <button
              key={v.key}
              type="button"
              role="tab"
              aria-selected={view === v.key}
              className={`view-switch__btn ${view === v.key ? 'view-switch__btn--active' : ''}`}
              onClick={() => switchView(v.key)}
            >
              {v.label}
            </button>
          ))}
        </div>
        {filter && (
          <span className="chip chip--warn">
            filter: {FILTER_LABELS[filter]}
            <button
              type="button"
              className="xlink"
              style={{ color: 'inherit', marginLeft: 6 }}
              title="Clear filter"
              onClick={() => setFilter(null)}
            >
              ✕
            </button>
          </span>
        )}
        <span style={{ flex: 1 }} />
        <button type="button" className="btn btn--ghost btn--sm" onClick={load}>
          Refresh
        </button>
      </div>

      {view === 'user' && renderByUser()}
      {view === 'eud' && renderByEud()}
      {view === 'cert' && renderByCert()}
    </>
  );
}
