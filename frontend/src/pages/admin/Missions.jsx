// Missions: the Data Sync mission table + create/edit/delete.
//   GET    /api/missions
//   POST   /api/missions { name, description, tool }   (tool: public | vbm)
//   PUT    /api/missions/{id} { description, tool }    (name is immutable)
//   DELETE /api/missions/{id}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, TextAreaField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getMissions, createMission, updateMission, deleteMission } from '../../api.js';
import { dateTime } from '../../format.js';

const TOOL_OPTIONS = [
  { value: 'public', label: 'Public' },
  { value: 'vbm', label: 'VBM' },
];

export default function Missions() {
  const [missions, setMissions] = useState(null);
  const [form, setForm] = useState({ name: '', description: '', tool: 'public' });
  const [editing, setEditing] = useState(null); // { id, name, description, tool }
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const confirm = useConfirm();

  const load = async () => {
    const m = await getMissions();
    if (m) setMissions(m);
  };

  useEffect(() => {
    load();
  }, []);

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await createMission(form);
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'Mission created.' });
      setForm({ name: '', description: '', tool: 'public' });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const saveEdit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await updateMission(editing.id, {
      description: editing.description,
      tool: editing.tool,
    });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Mission ${editing.name} updated.` });
      setEditing(null);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Update failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (m) => {
    if (!(await confirm(`Delete mission ${m.name}? Subscribed clients lose the feed.`))) return;
    const res = await deleteMission(m.id);
    if (res.ok) {
      if (editing?.id === m.id) setEditing(null);
      setFeedback({ ok: true, msg: `Mission ${m.name} deleted.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Delete failed (HTTP ${res.status || '—'}).` });
    }
  };

  const columns = [
    {
      key: 'name',
      header: 'Name',
      render: (m) => <span className="data-table__mono">{m.name}</span>,
    },
    { key: 'description', header: 'Description', render: (m) => m.description || '—' },
    {
      key: 'tool',
      header: 'Tool',
      render: (m) => <span className="chip chip--brand">{m.tool || 'public'}</span>,
    },
    { key: 'createTime', header: 'Created', render: (m) => dateTime(m.createTime) },
    {
      key: 'creatorUid',
      header: 'Creator',
      render: (m) => <span className="data-table__mono">{m.creatorUid || '—'}</span>,
    },
    {
      key: 'actions',
      header: '',
      render: (m) => (
        <span className="data-table__actions">
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() =>
              setEditing({
                id: m.id,
                name: m.name,
                description: m.description || '',
                tool: m.tool || 'public',
              })
            }
          >
            Edit
          </button>{' '}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(m)}>
            Delete
          </button>
        </span>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Missions</h1>
        <div className="page-head__sub">Data Sync missions &amp; feeds</div>
      </div>

      {editing ? (
        <Panel title={`Edit Mission · ${editing.name}`}>
          <form className="form" onSubmit={saveEdit}>
            <SelectField
              label="Tool"
              value={editing.tool}
              onChange={(v) => setEditing({ ...editing, tool: v })}
              options={TOOL_OPTIONS}
            />
            <TextAreaField
              label="Description"
              value={editing.description}
              onChange={(v) => setEditing({ ...editing, description: v })}
              placeholder="Mission intent / notes"
            />
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy}>
                {busy ? 'Saving…' : 'Save Changes'}
              </button>
              <button
                className="btn btn--ghost"
                type="button"
                onClick={() => setEditing(null)}
                disabled={busy}
              >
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
        <Panel title="New Mission">
          <form className="form" onSubmit={submit}>
            <Field
              label="Name"
              value={form.name}
              onChange={(v) => setForm({ ...form, name: v })}
              placeholder="OP NORTHWIND"
              required
            />
            <SelectField
              label="Tool"
              value={form.tool}
              onChange={(v) => setForm({ ...form, tool: v })}
              options={TOOL_OPTIONS}
            />
            <TextAreaField
              label="Description"
              value={form.description}
              onChange={(v) => setForm({ ...form, description: v })}
              placeholder="Mission intent / notes"
            />
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy || !form.name.trim()}>
                {busy ? 'Creating…' : 'Create Mission'}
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

      <Panel title={`Missions · ${missions?.length ?? 0}`}>
        <DataTable columns={columns} rows={missions} empty="No missions yet." />
      </Panel>
    </>
  );
}
