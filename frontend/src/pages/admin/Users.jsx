// Users: account table + "New User" form, with activate/deactivate + delete.
//   GET  /api/users                    (OTS paginated shape; api.js unwraps .results)
//   POST /api/users { username, displayName, role, enabled, password }   (native create)
//   POST /api/user/activate|deactivate { username }                      (OTS-compatible)
//   POST /api/user/password/reset { username, new_password }
//   POST /api/user/delete { username }

import { useEffect, useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { QRCodeSVG } from 'qrcode.react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField } from '../../components/Field.jsx';
import {
  getUsers,
  createUser,
  activateUser,
  deactivateUser,
  deleteUserByName,
  resetUserPassword,
  downloadEnrollmentPackage,
  generateAtakQr,
  deleteAtakQr,
  getOtsEuds,
} from '../../api.js';
import { dateTime } from '../../format.js';

const ROLES = [
  { value: 'administrator', label: 'Administrator' },
  { value: 'operator', label: 'Operator' },
  { value: 'viewer', label: 'Viewer' },
];

/** Admin-first role name out of the OTS roles array ([{ name, … }]). */
function roleOf(u) {
  const names = (u.roles ?? [])
    .map((r) => (typeof r === 'string' ? r : r?.name))
    .filter(Boolean);
  return names.includes('administrator') ? 'administrator' : names[0] ?? 'user';
}

export default function Users() {
  const [users, setUsers] = useState(null);
  const [devices, setDevices] = useState(null); // OTS /eud roster, for the per-user "Devices" column
  const [form, setForm] = useState({ username: '', displayName: '', role: 'operator', password: '' });
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const [qr, setQr] = useState(null); // { username, qrString, oneTime, expiresAt } | { username, error }
  const [qrBusy, setQrBusy] = useState('');

  const load = async () => {
    const [u, d] = await Promise.all([getUsers(), getOtsEuds()]);
    if (u) setUsers(u);
    if (d) setDevices(d);
  };

  /** This user's bound devices (StoredEud.Username == username), by username. */
  const devicesByUsername = useMemo(() => {
    const m = new Map();
    for (const d of devices ?? []) {
      if (!d.username) continue;
      const list = m.get(d.username);
      if (list) list.push(d);
      else m.set(d.username, [d]);
    }
    return m;
  }, [devices]);

  // Mint an enrollment QR. One-time by default (max:1) with a 7-day expiry —
  // the device scans tak://…/enroll?…&token=<JWT> and auto-enrolls a client
  // cert; the token dies after the first successful enrollment.
  const enrollQr = async (username) => {
    setQrBusy(username);
    // Clear any spent/prior token first: the POST upsert never resets
    // total_uses, so a fresh row is the only way to re-issue a working
    // one-time QR (this also invalidates any older unscanned QR).
    await deleteAtakQr(username);
    const exp = Math.floor(Date.now() / 1000) + 7 * 24 * 3600;
    const res = await generateAtakQr(username, { max: 1, exp });
    setQrBusy('');
    if (res.ok && res.body?.qr_string) {
      setQr({ username, qrString: res.body.qr_string, oneTime: true, expiresAt: exp * 1000 });
    } else {
      setQr({ username, error: res.body?.error || `Failed to generate QR (HTTP ${res.status || '—'}).` });
    }
  };

  useEffect(() => {
    load();
  }, []);

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await createUser({ ...form, enabled: true });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'User created.' });
      setForm({ username: '', displayName: '', role: 'operator', password: '' });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const columns = [
    { key: 'username', header: 'Username', render: (u) => <span className="data-table__mono">{u.username}</span> },
    { key: 'email', header: 'Email', render: (u) => u.email || '—' },
    { key: 'role', header: 'Role', render: (u) => <span className="chip chip--brand">{roleOf(u)}</span> },
    {
      key: 'active',
      header: 'Status',
      render: (u) => (
        <span className={`chip ${u.active ? 'chip--ok' : 'chip--off'}`}>
          {u.active ? 'active' : 'disabled'}
        </span>
      ),
    },
    { key: 'last_login_at', header: 'Last login', render: (u) => dateTime(u.last_login_at) },
    {
      key: 'devices',
      header: 'Devices',
      render: (u) => {
        const owned = devicesByUsername.get(u.username) ?? [];
        if (owned.length === 0) return '—';
        return (
          <div style={{ display: 'flex', gap: 4, flexWrap: 'wrap' }}>
            {owned.map((d) => (
              <Link
                key={d.uid}
                className="xlink xlink--chip"
                title={`${d.device || d.uid} — open in Devices`}
                to={`/admin/devices?uid=${encodeURIComponent(d.uid)}`}
              >
                <span className={`chip ${d.last_status === 'Connected' ? 'chip--ok' : 'chip--off'}`}>
                  {d.callsign || d.uid}
                </span>
              </Link>
            ))}
          </div>
        );
      },
    },
    {
      key: 'actions',
      header: '',
      render: (u) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end', flexWrap: 'wrap' }}>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            title={`Download an ATAK/WinTAK connection package for ${u.username}`}
            onClick={() => downloadEnrollmentPackage('atak', 'FT-TAK', undefined, u.username)}
          >
            ATAK pkg
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            title={`Download an iTAK connection package for ${u.username}`}
            onClick={() => downloadEnrollmentPackage('itak', 'FT-TAK', undefined, u.username)}
          >
            iTAK pkg
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            title={`Generate a one-time ATAK/iTAK enrollment QR for ${u.username} — scan it in the device to auto-enroll a certificate`}
            disabled={qrBusy === u.username}
            onClick={() => enrollQr(u.username)}
          >
            {qrBusy === u.username ? 'QR…' : 'Enroll QR'}
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={async () => {
              // eslint-disable-next-line no-alert
              const pw = window.prompt(`Set a new password for ${u.username}:`);
              if (pw) {
                const res = await resetUserPassword(u.username, pw);
                // eslint-disable-next-line no-alert
                window.alert(res.ok ? 'Password updated.' : res.body?.error || 'Failed to set password.');
              }
            }}
          >
            Reset PW
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={async () => {
              await (u.active ? deactivateUser(u.username) : activateUser(u.username));
              load();
            }}
          >
            {u.active ? 'Disable' : 'Enable'}
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={async () => { await deleteUserByName(u.username); load(); }}
          >
            Delete
          </button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Users</h1>
        <div className="page-head__sub">Accounts &amp; roles</div>
      </div>

      <Panel title="New User">
        <form className="form" onSubmit={submit}>
          <Field
            label="Username"
            value={form.username}
            onChange={(v) => setForm({ ...form, username: v })}
            placeholder="j.doe"
            required
          />
          <Field
            label="Display name"
            value={form.displayName}
            onChange={(v) => setForm({ ...form, displayName: v })}
            placeholder="Jane Doe"
          />
          <SelectField
            label="Role"
            value={form.role}
            onChange={(v) => setForm({ ...form, role: v })}
            options={ROLES}
          />
          <Field
            label="Password"
            type="password"
            value={form.password}
            onChange={(v) => setForm({ ...form, password: v })}
            placeholder="••••••••"
          />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.username.trim()}>
              {busy ? 'Creating…' : 'Create User'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title={`Users · ${users?.length ?? 0}`}>
        <DataTable columns={columns} rows={users} rowKey={(u) => u.username} empty="No users yet." />
      </Panel>

      {qr && (
        <div
          role="dialog"
          aria-modal="true"
          onClick={() => setQr(null)}
          style={{
            position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.6)', zIndex: 1000,
            display: 'flex', alignItems: 'center', justifyContent: 'center', padding: 16,
          }}
        >
          <div className="panel" onClick={(e) => e.stopPropagation()} style={{ maxWidth: 420, width: '100%', padding: 20 }}>
            <div style={{ display: 'flex', alignItems: 'baseline', justifyContent: 'space-between', gap: 12, marginBottom: 12 }}>
              <h2 style={{ margin: 0 }}>Enrollment QR · <span className="data-table__mono">{qr.username}</span></h2>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setQr(null)}>Close</button>
            </div>
            {qr.error ? (
              <div className="form-feedback form-feedback--error">{qr.error}</div>
            ) : (
              <div style={{ display: 'flex', flexDirection: 'column', alignItems: 'center', gap: 12 }}>
                <div style={{ background: '#fff', padding: 14, borderRadius: 10, lineHeight: 0 }}>
                  <QRCodeSVG value={qr.qrString} size={240} level="M" marginSize={1} />
                </div>
                <div className="page-head__sub" style={{ textAlign: 'center' }}>
                  Scan in <b>ATAK/iTAK</b> (or the device camera) to auto-enroll a client certificate.
                  {qr.oneTime && <> <b>One-time</b> — the token is spent on first enrollment</>}
                  {qr.expiresAt && <> · expires {dateTime(new Date(qr.expiresAt).toISOString())}</>}.
                </div>
                <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', justifyContent: 'center' }}>
                  <button
                    type="button"
                    className="btn btn--ghost btn--sm"
                    onClick={() => navigator.clipboard?.writeText(qr.qrString)}
                  >
                    Copy link
                  </button>
                  <button
                    type="button"
                    className="btn btn--ghost btn--sm"
                    onClick={() => enrollQr(qr.username)}
                    title="Generate a fresh one-time token (invalidates nothing already scanned)"
                  >
                    New QR
                  </button>
                </div>
                <div className="data-table__mono" style={{ fontSize: 10, opacity: 0.5, wordBreak: 'break-all', textAlign: 'center' }}>
                  {qr.qrString}
                </div>
              </div>
            )}
          </div>
        </div>
      )}
    </>
  );
}
