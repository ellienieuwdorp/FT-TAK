// API Keys: long-lived programmatic credentials (ftk_…) for scripts and
// integrations. The plaintext key is shown exactly once after creation; only
// its hash is stored server-side. Keys follow the owning user's current role
// and die with a disabled account.
//   GET    /api/apikeys
//   POST   /api/apikeys            { name, username?, expiresAt? }
//   PATCH  /api/apikeys/{id}       { name?, disabled? }
//   DELETE /api/apikeys/{id}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getApiKeys, createApiKey, updateApiKey, deleteApiKey } from '../../api.js';
import { dateTime } from '../../format.js';

const EMPTY_FORM = { name: '', username: '', expiresAt: '' };

export default function ApiKeys() {
  const confirm = useConfirm();
  const [keys, setKeys] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [created, setCreated] = useState(null); // { key, name } — shown once
  const [copied, setCopied] = useState(false);

  const load = async () => {
    const k = await getApiKeys();
    if (k) setKeys(k);
  };

  useEffect(() => {
    load();
  }, []);

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v }));

  const submit = async (e) => {
    e.preventDefault();
    if (!form.name.trim()) return;
    setBusy(true);
    setFeedback(null);
    const res = await createApiKey({
      name: form.name.trim(),
      username: form.username.trim() || undefined,
      // datetime-local is naive local time; send an absolute instant.
      expiresAt: form.expiresAt ? new Date(form.expiresAt).toISOString() : undefined,
    });
    setBusy(false);
    if (res.ok) {
      setForm(EMPTY_FORM);
      setCreated({ key: res.body.key, name: res.body.name });
      setCopied(false);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(created.key);
      setCopied(true);
    } catch {
      /* clipboard unavailable (http origin) — the key is selectable text */
    }
  };

  const toggle = async (k) => {
    await updateApiKey(k.id, { disabled: !k.disabled });
    load();
  };

  const remove = async (k) => {
    if (!(await confirm(`Delete API key ${k.name}? Anything using it loses access immediately.`))) return;
    await deleteApiKey(k.id);
    load();
  };

  const expired = (k) => k.expiresAt && new Date(k.expiresAt) <= new Date();

  const columns = [
    { key: 'name', header: 'Name', render: (k) => k.name },
    { key: 'prefix', header: 'Key', render: (k) => <span className="data-table__mono">{k.prefix}…</span> },
    { key: 'username', header: 'User', render: (k) => k.username },
    {
      key: 'status',
      header: 'Status',
      render: (k) => (
        <span className={`chip ${k.disabled || expired(k) ? 'chip--off' : 'chip--brand'}`}>
          {k.disabled ? 'disabled' : expired(k) ? 'expired' : 'active'}
        </span>
      ),
    },
    { key: 'createdAt', header: 'Created', render: (k) => dateTime(k.createdAt) },
    { key: 'expiresAt', header: 'Expires', render: (k) => dateTime(k.expiresAt) },
    { key: 'lastUsedAt', header: 'Last Used', render: (k) => dateTime(k.lastUsedAt) },
    {
      key: 'actions',
      header: '',
      render: (k) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => toggle(k)}>
            {k.disabled ? 'Enable' : 'Disable'}
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(k)}>
            Delete
          </button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">API Keys</h1>
        <div className="page-head__sub">Programmatic access credentials</div>
      </div>

      <Panel title="Create API Key">
        <p className="panel__note">
          Send the key in the <span className="data-table__mono">X-API-Key</span> header or as{' '}
          <span className="data-table__mono">Authorization: Bearer ftk_…</span>. A key acts as its
          user with that user&apos;s current role. Try it live in the{' '}
          <a href="/api/docs" target="_blank" rel="noreferrer">API docs</a>.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Name" value={form.name} onChange={set('name')} placeholder="monitoring script" required />
          <Field label="User (optional, defaults to you)" value={form.username} onChange={set('username')} placeholder="username" />
          <Field label="Expires (optional)" type="datetime-local" value={form.expiresAt} onChange={set('expiresAt')} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.name.trim()}>
              {busy ? 'Creating…' : 'Create Key'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>

        {created && (
          <div className="form-actions" style={{ marginTop: 16, flexWrap: 'wrap', alignItems: 'center' }}>
            <span className="form-feedback form-feedback--ok">
              Key “{created.name}” created — copy it now, it will not be shown again:
            </span>
            <span className="data-table__mono" style={{ wordBreak: 'break-all', userSelect: 'all' }}>
              {created.key}
            </span>
            <button type="button" className="btn btn--ghost btn--sm" onClick={copy}>
              {copied ? 'Copied ✓' : 'Copy'}
            </button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setCreated(null)}>
              Dismiss
            </button>
          </div>
        )}
      </Panel>

      <Panel title={`API Keys · ${keys?.length ?? 0}`}>
        <DataTable columns={columns} rows={keys} rowKey={(k) => k.id} empty="No API keys." />
      </Panel>
    </>
  );
}
