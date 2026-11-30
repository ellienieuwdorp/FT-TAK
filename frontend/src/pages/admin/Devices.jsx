// Devices: the EUD table. Live presence (callsign, status, last seen, last
// position, device/os/version) keeps polling the native /api/euds as before —
// the OTS /api/eud rows ship last_point:null, so they can't replace it.
// Ownership comes from the OTS /api/eud roster (username, phone) and the
// certificate binding from /api/certs (eudUid), both merged by uid and
// fetched once on mount + via the Refresh button.

import { useEffect, useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import CertChip, { bestCert } from '../../components/CertChip.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getEuds, getOtsEuds, getCerts, deleteEud } from '../../api.js';
import { coord, isStale, relativeTime } from '../../format.js';

export default function Devices() {
  const [euds, setEuds] = useState(null);
  const [otsEuds, setOtsEuds] = useState(null); // ownership roster (by uid)
  const [certs, setCerts] = useState(null); // issued-cert ledger
  const [q, setQ] = useState(''); // free-text search over callsign/uid/owner/team/platform
  const confirm = useConfirm();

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
        <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(e)}>
          Delete
        </button>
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
    </>
  );
}
