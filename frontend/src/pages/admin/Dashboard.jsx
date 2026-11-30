// Admin dashboard: counter tiles from /api/stats + server health from
// /api/health, live process telemetry from /api/stats/system, the fleet
// breakdown + EUD table from /api/stats/devices, and cert mapping from
// /api/certs. Values fall back to em-dashes while the backend is warming up.

import { useEffect, useMemo, useState } from 'react';
import StatTile from '../../components/StatTile.jsx';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import CertificatesPanel from '../../components/CertificatesPanel.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getStats,
  getHealth,
  getSystemStats,
  getDeviceStats,
  getCerts,
  getRestartPending,
  restartServer,
  downloadTruststore,
  downloadEnrollmentPackage,
} from '../../api.js';
import { dateTime, duration, humanBytes, relativeTime } from '../../format.js';

const fmt = (n) => (n == null ? '—' : Number(n).toLocaleString('en-GB'));
const pct = (n) => (n == null || Number.isNaN(Number(n)) ? null : Math.max(0, Math.min(100, Number(n))));
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

/** A labelled CSS meter bar (0–100%) in the control-surface language. */
function MeterBar({ value, tone = 'brand' }) {
  const v = pct(value);
  return (
    <div className="meter">
      <div className={`meter__fill meter__fill--${tone}`} style={{ width: `${v ?? 0}%` }} />
    </div>
  );
}

/** Horizontal breakdown list: [{ label, sub?, count }] with proportion bars. */
function Breakdown({ rows, empty }) {
  const max = Math.max(1, ...rows.map((r) => r.count));
  if (rows.length === 0) return <p className="note">{empty}</p>;
  return (
    <div className="breakdown">
      {rows.map((r) => (
        <div className="breakdown__row" key={r.key}>
          <div className="breakdown__label">
            <span className="data-table__mono">{r.label}</span>
            {r.sub && <span className="breakdown__sub">{r.sub}</span>}
          </div>
          <div className="breakdown__bar">
            <span className="breakdown__fill" style={{ width: `${(r.count / max) * 100}%` }} />
          </div>
          <span className="breakdown__count num">{fmt(r.count)}</span>
        </div>
      ))}
    </div>
  );
}

export default function Dashboard() {
  const confirm = useConfirm();
  const [stats, setStats] = useState(null);
  const [health, setHealth] = useState(null);
  const [sys, setSys] = useState(null);
  const [fleet, setFleet] = useState(null);
  const [certs, setCerts] = useState(null);

  useEffect(() => {
    let alive = true;
    const load = async () => {
      const [s, h, sy, fl, ct] = await Promise.all([
        getStats(),
        getHealth(),
        getSystemStats(),
        getDeviceStats(),
        getCerts(),
      ]);
      if (!alive) return;
      // No-op guards: unchanged payloads keep object identity so the live 5s
      // poll doesn't re-render tiles/tables (no flicker).
      if (s) setStats((p) => (same(p, s) ? p : s));
      if (h) setHealth((p) => (same(p, h) ? p : h));
      if (sy) setSys((p) => (same(p, sy) ? p : sy));
      if (fl) setFleet((p) => (same(p, fl) ? p : fl));
      if (ct) setCerts((p) => (same(p, ct) ? p : ct));
    };
    load();
    const timer = setInterval(load, 5000);
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, []);

  const s = stats ?? {};
  const healthy = (health?.status ?? '').toLowerCase() === 'ok';
  const host = window.location.hostname || 'localhost';
  const cpu = pct(sys?.cpuPercent);
  const stor = pct(sys?.storage?.usedPercent);

  const [restarting, setRestarting] = useState(false);
  const [supervised, setSupervised] = useState(true);
  useEffect(() => {
    let alive = true;
    (async () => {
      const r = await getRestartPending();
      // Only warn on an explicit false — older servers omit the flag.
      if (alive && r) setSupervised(r.supervised !== false);
    })();
    return () => {
      alive = false;
    };
  }, []);

  const doRestart = async () => {
    const msg = supervised
      ? 'Restart the server now? Clients reconnect automatically.'
      : 'No process supervisor detected (bare `dotnet run`?). Restarting will STOP the server and it must be started again by hand. Continue?';
    if (!(await confirm(msg))) return;
    setRestarting(true);
    const res = await restartServer();
    if (!res?.ok) {
      // A 403/network failure means the server never went down — without this
      // check the first health poll "succeeds" and fakes a completed restart.
      setRestarting(false);
      window.alert(res?.body?.error || 'Restart request failed — are you still signed in?');
      return;
    }
    // Give the process time to exit, then poll health until it answers again —
    // more honest than a blind fixed-delay reload behind nginx.
    const until = Date.now() + 120000;
    const poll = async () => {
      if (Date.now() > until) {
        setRestarting(false);
        return;
      }
      const h = await getHealth();
      if (h) {
        window.location.reload();
        return;
      }
      setTimeout(poll, 2000);
    };
    setTimeout(poll, 3000);
  };

  // Cert mapping: index issued certs by common name (several devices may share
  // a username cert, so a CN can map to more than one). A device matches by
  // callsign == commonName; the newest non-revoked cert (else the newest) wins.
  const certsByCn = useMemo(() => {
    const map = new Map();
    for (const c of certs?.issued ?? []) {
      const cn = String(c.commonName ?? '').toLowerCase();
      if (!cn) continue;
      if (!map.has(cn)) map.set(cn, []);
      map.get(cn).push(c);
    }
    return map;
  }, [certs]);

  const certFor = (callsign) => {
    const list = certsByCn.get(String(callsign ?? '').toLowerCase());
    if (!list || list.length === 0) return null;
    const ms = (c) => {
      const t = Date.parse(c.issuedAt);
      return Number.isNaN(t) ? 0 : t;
    };
    const sorted = [...list].sort((a, b) => ms(b) - ms(a));
    return sorted.find((c) => !c.revoked) ?? sorted[0];
  };

  const platformRows = (fleet?.byPlatform ?? []).map((r) => ({
    key: r.platform || '—',
    label: r.platform || 'Unknown',
    count: r.count ?? 0,
  }));
  const versionRows = (fleet?.byVersion ?? []).map((r) => ({
    key: `${r.platform}|${r.version}`,
    label: r.version || '—',
    sub: r.platform || '',
    count: r.count ?? 0,
  }));

  const deviceColumns = [
    { key: 'callsign', header: 'Callsign', render: (d) => <span className="data-table__mono">{d.callsign || '—'}</span> },
    { key: 'device', header: 'Device', render: (d) => d.device || '—' },
    { key: 'platform', header: 'Platform', render: (d) => (d.platform ? <span className="chip chip--brand">{d.platform}</span> : '—') },
    { key: 'os', header: 'OS', render: (d) => d.os || '—' },
    { key: 'uid', header: 'UID', render: (d) => <span className="data-table__mono" title={d.uid}>{d.uid}</span> },
    { key: 'version', header: 'Version', render: (d) => d.version || '—' },
    { key: 'team', header: 'Team', render: (d) => d.team || '—' },
    { key: 'lastSeen', header: 'Last Seen', render: (d) => relativeTime(d.lastSeen) },
    {
      key: 'cert',
      header: 'Mapped Cert',
      render: (d) => {
        const c = certFor(d.callsign);
        if (!c) return '—';
        return (
          <span style={{ display: 'inline-flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
            <span className="data-table__mono" title={c.serialNumber}>
              {(c.serialNumber || '').slice(0, 12)}
            </span>
            <span className="breakdown__sub">exp {dateTime(c.notAfter)}</span>
            {c.revoked && <span className="chip chip--off">revoked</span>}
          </span>
        );
      },
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Dashboard</h1>
        <div className="page-head__sub">Situational overview · FT-TAK server</div>
      </div>

      <div className="stat-grid">
        <StatTile label="EUDs Online" value={fmt(s.eudsOnline)} hint="live devices" />
        <StatTile label="CoT Stored" value={fmt(s.cotStored)} hint="events persisted" />
        <StatTile label="Missions" value={fmt(s.missions)} hint="data sync" />
        <StatTile label="Federations" value={fmt(s.federations)} hint="server links" />
        <StatTile label="Data Packages" value={fmt(s.dataPackages)} hint="hash-addressed" />
        <StatTile label="Groups" value={fmt(s.groups)} hint="RBAC scopes" />
        <StatTile label="Users" value={fmt(s.users)} hint="accounts" />
        <StatTile label="Certificates" value={fmt(s.certificates)} hint="issued" />
        <StatTile label="Plugins" value={fmt(s.plugins)} hint="registered" />
      </div>

      <Panel title="Server Performance">
        <div className="perf-grid">
          <div className="perf-tile">
            <div className="perf-tile__label">CPU</div>
            <div className="perf-tile__value num">{cpu == null ? '—' : `${cpu.toFixed(0)}%`}</div>
            <MeterBar value={cpu} tone={cpu != null && cpu >= 85 ? 'fault' : cpu != null && cpu >= 60 ? 'warn' : 'brand'} />
            <div className="perf-tile__hint">{sys?.processorCount != null ? `${sys.processorCount} cores` : '—'}</div>
          </div>
          <div className="perf-tile">
            <div className="perf-tile__label">Memory · Working Set</div>
            <div className="perf-tile__value num">{humanBytes(sys?.memory?.workingSetBytes)}</div>
            <div className="perf-tile__hint">
              managed {humanBytes(sys?.memory?.managedBytes)} · heap {humanBytes(sys?.memory?.gcHeapBytes)}
            </div>
          </div>
          <div className="perf-tile" title={sys?.storage?.path ? `Data volume: ${sys.storage.path}` : undefined}>
            <div className="perf-tile__label">Storage · Data Volume</div>
            <div className="perf-tile__value num">
              {sys?.storage ? `${humanBytes(sys.storage.usedBytes)} / ${humanBytes(sys.storage.totalBytes)}` : '—'}
            </div>
            <MeterBar value={stor} tone={stor != null && stor >= 90 ? 'fault' : stor != null && stor >= 75 ? 'warn' : 'brand'} />
            <div className="perf-tile__hint">
              {sys
                ? (sys.storage
                    ? `${humanBytes(sys.storage.availableBytes)} free${stor != null ? ` · ${stor.toFixed(0)}% used` : ''}`
                    : 'disk usage unavailable')
                : '—'}
            </div>
          </div>
          <div className="perf-tile">
            <div className="perf-tile__label">Threads</div>
            <div className="perf-tile__value num">{fmt(sys?.threads)}</div>
            <div className="perf-tile__hint">
              GC {fmt(sys?.gc?.gen0)}/{fmt(sys?.gc?.gen1)}/{fmt(sys?.gc?.gen2)}
            </div>
          </div>
          <div className="perf-tile" title={sys?.startedAt ? `Started ${dateTime(sys.startedAt)}` : undefined}>
            <div className="perf-tile__label">Uptime</div>
            <div className="perf-tile__value num">{duration(sys?.uptimeSeconds)}</div>
            <div className="perf-tile__hint">
              {sys?.startedAt ? `since ${dateTime(sys.startedAt)}` : '—'}
            </div>
          </div>
        </div>
        <p className="note" style={{ marginTop: 12 }}>
          {sys ? `${sys.runtime || 'runtime —'} · ${sys.os || 'os —'}` : 'Waiting on /api/stats/system…'}
        </p>
      </Panel>

      <Panel title="Fleet">
        <div className="fleet-grid">
          <div>
            <div className="fleet-grid__head">Devices by platform</div>
            <Breakdown rows={platformRows} empty="No devices reporting." />
          </div>
          <div>
            <div className="fleet-grid__head">App versions</div>
            <Breakdown rows={versionRows} empty="No versions reporting." />
          </div>
        </div>
      </Panel>

      <Panel title={`End User Devices · ${fleet?.devices?.length ?? 0}`}>
        <DataTable
          columns={deviceColumns}
          rows={fleet?.devices ?? null}
          rowKey={(d) => d.uid}
          empty="No devices have reported in."
        />
      </Panel>

      <Panel title="Server Health">
        <div className="health-row">
          <div className="kv">
            <span className="k">Status</span>
            <span className="v">
              <span className={`chip ${healthy ? 'chip--ok' : 'chip--off'}`}>
                <span className="chip__dot" />
                {health?.status ? String(health.status).toUpperCase() : 'UNKNOWN'}
              </span>
            </span>
          </div>
          <div className="kv">
            <span className="k">CoT TCP Port</span>
            <span className="v">{health?.tcpPort ?? '—'}</span>
          </div>
          <div className="kv">
            <span className="k">DB Provider</span>
            <span className="v">{health?.provider ?? '—'}</span>
          </div>
          <div className="kv">
            <span className="k">Realtime Hub</span>
            <span className="v">/hub/cot</span>
          </div>
        </div>
        {!health && (
          <p className="note">Waiting on the server — /api/health is not responding yet.</p>
        )}
        <div className="form-actions" style={{ marginTop: 12 }}>
          <button type="button" className="btn btn--ghost" disabled={restarting} onClick={doRestart}>
            {restarting ? 'Restarting…' : 'Restart server'}
          </button>
          {restarting && (
            <span className="note">Waiting for /api/health to come back — the page reloads automatically.</span>
          )}
        </div>
      </Panel>

      <Panel title="TAK Client Connection">
        <div className="health-row">
          <div className="kv"><span className="k">Host</span><span className="v">{host}</span></div>
          <div className="kv"><span className="k">Streaming (TLS)</span><span className="v">{health?.tlsPort ?? 8089}</span></div>
          <div className="kv"><span className="k">Cert Enroll</span><span className="v">{health?.enrollPort ?? 8446}</span></div>
          <div className="kv"><span className="k">Secure API</span><span className="v">{health?.secureApiPort ?? 8443}</span></div>
          <div className="kv"><span className="k">Plaintext CoT</span><span className="v">{health?.tcpPort ?? 8087}</span></div>
        </div>
        <p className="note" style={{ marginTop: 12 }}>
          Easiest path — download a ready-to-import connection package. It bundles the CA truststore,
          a freshly-issued client certificate, and the TLS connection profile for <b>{host}:{health?.tlsPort ?? 8089}</b>.
          Import it into the client and it connects over mTLS immediately — no manual enrollment.
          The packages differ per client, so pick the right one:
        </p>
        <div className="form-actions" style={{ marginTop: 10, flexWrap: 'wrap', gap: 8 }}>
          <button type="button" className="btn" onClick={() => downloadEnrollmentPackage('atak', 'FT-TAK')}>
            Download ATAK / WinTAK package (.zip)
          </button>
          <button type="button" className="btn" onClick={() => downloadEnrollmentPackage('itak', 'FT-TAK')}>
            Download iTAK package (.zip)
          </button>
          <button type="button" className="btn btn--ghost" onClick={downloadTruststore}>
            CA truststore only (.p12)
          </button>
        </div>
      </Panel>

      <CertificatesPanel compact />
    </>
  );
}
