// Users: account table + "New User" form, with activate/deactivate + delete.
//   GET  /api/users                    (OTS paginated shape; api.js unwraps .results)
//   POST /api/users { username, displayName, role, enabled, password }   (native create)
//   POST /api/user/activate|deactivate { username }                      (OTS-compatible)
//   POST /api/user/password/reset { username, new_password }
//   POST /api/user/delete { username }

import { useEffect, useState } from 'react';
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
  const [form, setForm] = useState({ username: '', displayName: '', role: 'operator', password: '' });
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);

  const load = async () => {
    const u = await getUsers();
    if (u) setUsers(u);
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
    </>
  );
}
