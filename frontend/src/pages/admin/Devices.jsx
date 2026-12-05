// Devices: the EUD table. Live presence (callsign, status, last seen, last
// position, device/os/version) keeps polling the native /api/euds as before —
// the OTS /api/eud rows ship last_point:null, so they can't replace it.
// Ownership comes from the OTS /api/eud roster (username, phone) and the
// certificate binding from /api/certs (eudUid), both merged by uid and
// fetched once on mount + via the Refresh button.

import { useEffect, useMemo, useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import CertChip, { bestCert } from '../../components/CertChip.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getEuds, getOtsEuds, getCerts, deleteEud, getDevicePolicy } from '../../api.js';
import { coord, isStale, relativeTime, dateTime } from '../../format.js';

const STATUS_LABEL = {
  'up-to-date': 'Up to date',
  stale: 'Stale',
  pending: 'Pending',
  'not-tracked': 'Not tracked',
};

function StatusChip({ status }) {
  const tone = status === 'up-to-date' ? 'chip--ok' : status === 'stale' ? 'chip--warn' : 'chip--off';
  return <span className={`chip ${tone}`}>{STATUS_LABEL[status] || status}</span>;
}

export default function Devices() {
  const [euds, setEuds] = useState(null);
  const [otsEuds, setOtsEuds] = useState(null); // ownership roster (by uid)
  const [certs, setCerts] = useState(null); // issued-cert ledger
  const [q, setQ] = useState(''); // free-text search over callsign/uid/owner/team/platform
  const [policy, setPolicy] = useState(null); // { uid, callsign, data, error } | null
  const confirm = useConfirm();
  const [searchParams] = useSearchParams();
  const deepLinkUid = useRef(searchParams.get('uid')); // ?uid= from the Users page "Devices" link

  const openPolicy = async (eud) => {
    setPolicy({ uid: eud.uid, callsign: eud.callsign || eud.uid, data: null, error: null });
    const data = await getDevicePolicy(eud.uid);
    setPolicy((p) => (p?.uid === eud.uid ? { ...p, data, error: data ? null : 'Failed to load policy overview.' } : p));
  };

  // Ownership + certificate bindings change rarely: mount + Refresh only.
  const loadBindings = async () => {
    const [certData, ots] = await Promise.all([getCerts(), getOtsEuds()]);
    if (certData) setCerts(certData.issued ?? []);
    if (ots) setOtsEuds(ots);
  };

  const reload = async () => {
    const e = await getEuds(true); // include stale so OFFLINE devices still list
    if (e) setEuds(e);
    loadBindings();
  };

  useEffect(() => {
    let alive = true;
    const load = async () => {
      const e = await getEuds(true); // include stale so OFFLINE devices still list
      if (alive && e) setEuds(e);
    };
    load();
    loadBindings();
    const timer = setInterval(load, 5000);
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, []);

  // Deep link from the Users page ("Devices" chip) — open that device's
  // policy once its row shows up, then forget the link so a later close
  // doesn't keep reopening it on every 5s poll.
  useEffect(() => {
    if (!deepLinkUid.current || !euds) return;
    const match = euds.find((e) => e.uid === deepLinkUid.current);
    if (match) {
      deepLinkUid.current = null;
      openPolicy(match);
    }
  }, [euds]);

  /** OTS row by uid — owner username + phone for the presence rows. */
  const otsByUid = useMemo(() => {
    const m = new Map();
    for (const row of otsEuds ?? []) m.set(row.uid, row);
    return m;
  }, [otsEuds]);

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

  /** Devices after the free-text search (callsign/uid/owner/team/platform). */
  const shownEuds = useMemo(() => {
    if (!euds) return null;
    const s = q.trim().toLowerCase();
    if (!s) return euds;
    return euds.filter((e) => {
      const o = otsByUid.get(e.uid) ?? {};
      return [e.callsign, e.uid, o.username, o.team, o.device, o.platform]
        .some((v) => String(v ?? '').toLowerCase().includes(s));
    });
  }, [euds, q, otsByUid]);

  const remove = async (eud) => {
    if (!(await confirm(`Remove ${eud.callsign || eud.uid} from the roster? Revoke its certificate too to block reconnection.`))) {
      return;
    }
    await deleteEud(eud.uid);
    reload();
  };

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
      key: 'device',
      header: 'Device',
      render: (e) => {
        const ots = otsByUid.get(e.uid);
        const device = e.device || ots?.device;
        const os = e.os || ots?.os;
        if (!device && !os) return '—';
        return `${device || '—'}${os ? ` · ${os}` : ''}`;
      },
    },
    {
      key: 'version',
      header: 'Version',
      render: (e) => e.takVersion || otsByUid.get(e.uid)?.version || '—',
    },
    { key: 'platform', header: 'Platform', render: (e) => e.platform || '—' },
    {
      key: 'owner',
      header: 'Owner',
      render: (e) => {
        const ots = otsByUid.get(e.uid);
        if (!ots?.username) return '—';
        return (
          <Link
            className="xlink"
            title={ots.phone_number || 'Open in Security Map'}
            to={`/admin/security-map#user=${encodeURIComponent(ots.username)}`}
          >
            <span className="data-table__mono">{ots.username}</span>
          </Link>
        );
      },
    },
    {
      key: 'ip',
      header: 'IP',
      // last connection source — only the OTS roster rows carry it
      render: (e) => <span className="data-table__mono">{otsByUid.get(e.uid)?.last_ip ?? '—'}</span>,
    },
    {
      key: 'team',
      header: 'Team',
      render: (e) => (e.teamName ? `${e.teamName} · ${e.teamRole || '—'}` : '—'),
    },
    {
      key: 'status',
      header: 'Status',
      render: (e) => {
        const offline = isStale(e.lastSeen);
        return (
          <span className={`chip ${offline ? 'chip--off' : 'chip--ok'}`}>
            <span className="chip__dot" />
            {offline ? 'OFFLINE' : 'ONLINE'}
          </span>
        );
      },
    },
    { key: 'lastSeen', header: 'Last Seen', render: (e) => relativeTime(e.lastSeen) },
    {
      key: 'pos',
      header: 'Last Position',
      render: (e) => (
        <span className="data-table__mono">{coord(e.lastPoint?.lat, e.lastPoint?.lon)}</span>
      ),
    },
    {
      key: 'cert',
      header: 'Certificate',
      render: (e) => {
        const cert = bestCert(certsByEud.get(e.uid));
        const to = cert
          ? `/admin/security-map#cert=${encodeURIComponent(cert.serialNumber)}`
          : `/admin/security-map#eud=${encodeURIComponent(e.uid)}`;
        return (
          <Link className="xlink xlink--chip" title="Open in Security Map" to={to}>
            <CertChip cert={cert} />
          </Link>
        );
      },
    },
    {
      key: 'actions',
      header: '',
      render: (e) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => openPolicy(e)}>
            Policy
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(e)}>
            Delete
          </button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">EUDs</h1>
        <div className="page-head__sub">End User Devices on the network</div>
        <input
          className="field__input"
          style={{ maxWidth: 300, marginTop: 8 }}
          value={q}
          onChange={(e) => setQ(e.target.value)}
          placeholder="Search callsign, UID, owner, team, platform…"
          aria-label="Search devices"
        />
      </div>
      <Panel
        title={`EUDs · ${shownEuds?.length ?? 0}`}
        actions={
          <button type="button" className="btn btn--ghost btn--sm" onClick={reload}>
            Refresh
          </button>
        }
      >
        <DataTable
          columns={columns}
          rows={shownEuds}
          rowKey={(e) => e.uid}
          empty={q ? 'No devices match your search.' : 'No devices have reported presence yet.'}
        />
      </Panel>

      {policy && (
        <div
          role="dialog"
          aria-modal="true"
          onClick={() => setPolicy(null)}
          style={{
            position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.6)', zIndex: 1000,
            display: 'flex', alignItems: 'center', justifyContent: 'center', padding: 16,
          }}
        >
          <div
            className="panel"
            onClick={(e) => e.stopPropagation()}
            style={{ maxWidth: 720, width: '100%', maxHeight: '85vh', overflowY: 'auto', padding: 20 }}
          >
            <div style={{ display: 'flex', alignItems: 'baseline', justifyContent: 'space-between', gap: 12, marginBottom: 12 }}>
              <h2 style={{ margin: 0 }}>Policy · <span className="data-table__mono">{policy.callsign}</span></h2>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setPolicy(null)}>Close</button>
            </div>

            {policy.error && <div className="form-feedback form-feedback--error">{policy.error}</div>}
            {!policy.data && !policy.error && <div className="page-head__sub">Loading…</div>}

            {policy.data && (
              <PolicyDetail data={policy.data} />
            )}
          </div>
        </div>
      )}
    </>
  );
}

/** Policy/receipt detail for one device: cert, pushed items, channel grants. */
function PolicyDetail({ data }) {
  const items = [
    ...(data.dataPackages ?? []).map((r) => ({ ...r, kind: 'Data package' })),
    ...(data.apks ?? []).map((r) => ({ ...r, kind: 'APK' })),
    ...(data.profiles ?? []).map((r) => ({ ...r, kind: 'Profile pref' })),
    ...(data.mapSources ?? []).map((r) => ({ ...r, kind: 'Map source' })),
  ];

  const itemColumns = [
    { key: 'name', header: 'Item', render: (r) => <span className="data-table__mono">{r.name}</span> },
    { key: 'kind', header: 'Kind', render: (r) => r.kind },
    { key: 'assignedVia', header: 'Assigned', render: (r) => r.assignedVia },
    { key: 'status', header: 'Status', render: (r) => <StatusChip status={r.status} /> },
    { key: 'lastDelivered', header: 'Last Delivered', render: (r) => (r.lastDelivered ? relativeTime(r.lastDelivered) : '—') },
  ];

  const channelColumns = [
    { key: 'channel', header: 'Channel', render: (r) => <span className="data-table__mono">{r.channel}</span> },
    {
      key: 'out',
      header: 'Out (publish)',
      render: (r) => <span className={`chip ${r.canOut && !r.mutedOut ? 'chip--ok' : 'chip--off'}`}>{r.canOut ? (r.mutedOut ? 'muted' : 'on') : 'off'}</span>,
    },
    {
      key: 'in',
      header: 'In (receive)',
      render: (r) => <span className={`chip ${r.canIn && !r.mutedIn ? 'chip--ok' : 'chip--off'}`}>{r.canIn ? (r.mutedIn ? 'muted' : 'on') : 'off'}</span>,
    },
  ];

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
      <div className="page-head__sub">
        {data.username ? <>Owner <b>{data.username}</b> · </> : null}
        {data.device || '—'}{data.os ? ` · ${data.os}` : ''} · {data.platform || '—'}
        {data.lastSeen ? <> · last seen {relativeTime(data.lastSeen)}</> : null}
      </div>

      <div>
        <h3 style={{ margin: '0 0 8px' }}>Certificate</h3>
        {data.cert ? (
          <div className="page-head__sub">
            <span className="data-table__mono">{data.cert.commonName}</span> · serial{' '}
            <span className="data-table__mono">{data.cert.serialNumber}</span>
            {' · '}
            {data.cert.revoked ? (
              <span className="chip chip--off">revoked {dateTime(data.cert.revokedAt)}</span>
            ) : (
              <span className="chip chip--ok">valid until {dateTime(data.cert.notAfter)}</span>
            )}
          </div>
        ) : (
          <div className="page-head__sub">No certificate on file for this device.</div>
        )}
      </div>

      <div>
        <h3 style={{ margin: '0 0 8px' }}>Packages, profiles &amp; maps</h3>
        <DataTable columns={itemColumns} rows={items} rowKey={(r) => `${r.kind}:${r.id}`} empty="Nothing assigned." />
      </div>

      <div>
        <h3 style={{ margin: '0 0 8px' }}>Channels</h3>
        <DataTable columns={channelColumns} rows={data.channels ?? []} rowKey={(r) => r.channel} empty="No channel grants." />
      </div>
    </div>
  );
}
