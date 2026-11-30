// Federations: server-to-server links table + create/edit/toggle/delete.
//   GET    /api/federations
//   POST   /api/federations { name, host, port, protocol, enabled }  (protocol v1|v2)
//   PUT    /api/federations/{id} { name?, host?, port?, protocol?, enabled? }
//   DELETE /api/federations/{id}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getFederations, createFederation, updateFederation, deleteFederation } from '../../api.js';
import { dateTime } from '../../format.js';

const PROTOCOL_OPTIONS = [
  { value: 'v1', label: 'v1' },
  { value: 'v2', label: 'v2' },
];

const EMPTY = { name: '', host: '', port: '9000', protocol: 'v2', enabled: true };

export default function Federations() {
  const [federations, setFederations] = useState(null);
  const [form, setForm] = useState(EMPTY);
  const [editing, setEditing] = useState(null); // { id, name, host, port, protocol, enabled }
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const confirm = useConfirm();

  const load = async () => {
    const f = await getFederations();
    if (f) setFederations(f);
  };

  useEffect(() => {
    load();
  }, []);

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await createFederation({ ...form, port: Number(form.port) });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'Federation added.' });
      setForm(EMPTY);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const saveEdit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await updateFederation(editing.id, {
      name: editing.name,
      host: editing.host,
      port: Number(editing.port),
      protocol: editing.protocol,
      enabled: editing.enabled,
    });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Federation ${editing.name} updated.` });
      setEditing(null);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Update failed (HTTP ${res.status || '—'}).` });
    }
  };

  const toggle = async (f) => {
    const res = await updateFederation(f.id, { enabled: !f.enabled });
    if (res.ok) load();
    else setFeedback({ ok: false, msg: res.body?.error || `Toggle failed (HTTP ${res.status || '—'}).` });
  };

  const remove = async (f) => {
    if (!(await confirm(`Delete federation ${f.name} (${f.host}:${f.port})?`))) return;
    const res = await deleteFederation(f.id);
    if (res.ok) {
      if (editing?.id === f.id) setEditing(null);
      setFeedback({ ok: true, msg: `Federation ${f.name} deleted.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Delete failed (HTTP ${res.status || '—'}).` });
    }
  };

  const columns = [
    { key: 'name', header: 'Name', render: (f) => <span className="data-table__mono">{f.name}</span> },
    {
      key: 'endpoint',
      header: 'Endpoint',
      render: (f) => <span className="data-table__mono">{f.host}:{f.port}</span>,
    },
    {
      key: 'protocol',
      header: 'Protocol',
      render: (f) => <span className="chip chip--brand">{(f.protocol || 'v1').toUpperCase()}</span>,
    },
    {
      key: 'status',
      header: 'Status',
      render: (f) => {
        const on = f.enabled;
        const label = f.status || (on ? 'enabled' : 'disabled');
        return (
          <span className={`chip ${on ? 'chip--ok' : 'chip--off'}`}>
            <span className="chip__dot" />
            {String(label).toUpperCase()}
          </span>
        );
      },
    },
    { key: 'createdAt', header: 'Created', render: (f) => dateTime(f.createdAt) },
    {
      key: 'actions',
      header: '',
      render: (f) => (
        <span className="data-table__actions">
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() =>
              setEditing({
                id: f.id,
                name: f.name || '',
                host: f.host || '',
                port: String(f.port || 9000),
                protocol: f.protocol || 'v2',
                enabled: !!f.enabled,
              })
            }
          >
            Edit
          </button>{' '}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => toggle(f)}>
            {f.enabled ? 'Disable' : 'Enable'}
          </button>{' '}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(f)}>
            Delete
          </button>
        </span>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Federations</h1>
        <div className="page-head__sub">Server-to-server CoT routing</div>
      </div>

      {editing ? (
        <Panel title={`Edit Federation · ${editing.name}`}>
          <form className="form" onSubmit={saveEdit}>
            <Field label="Name" value={editing.name} onChange={(v) => setEditing({ ...editing, name: v })} required />
            <Field label="Host" value={editing.host} onChange={(v) => setEditing({ ...editing, host: v })} required />
            <Field label="Port" type="number" value={editing.port} onChange={(v) => setEditing({ ...editing, port: v })} />
            <SelectField
              label="Protocol"
              value={editing.protocol}
              onChange={(v) => setEditing({ ...editing, protocol: v })}
              options={PROTOCOL_OPTIONS}
            />
            <CheckField
              label="Enabled"
              checked={editing.enabled}
              onChange={(v) => setEditing({ ...editing, enabled: v })}
            />
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy || !editing.name.trim() || !editing.host.trim()}>
                {busy ? 'Saving…' : 'Save Changes'}
              </button>
              <button className="btn btn--ghost" type="button" onClick={() => setEditing(null)} disabled={busy}>
                Cancel
              </button>
              {feedback && (
                <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                  {feedback.msg}
                </span>
              )}
            </div>
          </form>
        </Panel>
      ) : (
        <Panel title="New Federation">
          <form className="form" onSubmit={submit}>
            <Field
              label="Name"
              value={form.name}
              onChange={(v) => setForm({ ...form, name: v })}
              placeholder="HQ-UPLINK"
              required
            />
            <Field
              label="Host"
              value={form.host}
              onChange={(v) => setForm({ ...form, host: v })}
              placeholder="takserver.example.mil"
              required
            />
            <Field
              label="Port"
              type="number"
              value={form.port}
              onChange={(v) => setForm({ ...form, port: v })}
              placeholder="9000"
            />
            <SelectField
              label="Protocol"
              value={form.protocol}
              onChange={(v) => setForm({ ...form, protocol: v })}
              options={PROTOCOL_OPTIONS}
            />
            <CheckField
              label="Enabled"
              checked={form.enabled}
              onChange={(v) => setForm({ ...form, enabled: v })}
            />
            <div className="form-actions">
              <button
                className="btn"
                type="submit"
                disabled={busy || !form.name.trim() || !form.host.trim()}
              >
                {busy ? 'Adding…' : 'Add Federation'}
              </button>
              {feedback && (
                <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                  {feedback.msg}
                </span>
              )}
            </div>
          </form>
        </Panel>
      )}

      <Panel title={`Federations · ${federations?.length ?? 0}`}>
        <DataTable columns={columns} rows={federations} empty="No federation links configured." />
      </Panel>
    </>
  );
}
