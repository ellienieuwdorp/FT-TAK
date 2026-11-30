// Device Profiles: preference entries pushed to TAK devices in the
// enrollment profile and/or on every connection.
//   GET    /api/profiles
//   POST   /api/profiles   { preferenceKey, preferenceValue, valueClass?,
//                            enrollment?, connection?, active?, eudUid? }
//   PUT    /api/profiles/{id}  (same body, partial ok)
//   DELETE /api/profiles/{id}

import { useEffect, useRef, useState } from 'react';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { CheckField, Field, SelectField } from '../../components/Field.jsx';
import {
  getProfiles,
  createProfile,
  updateProfile,
  deleteProfile,
  getTeams,
  getUsers,
  previewProfiles,
  exportProfiles,
  importProfiles,
} from '../../api.js';
import { dateTime } from '../../format.js';

const VALUE_CLASSES = [
  { value: 'class java.lang.String', label: 'String' },
  { value: 'class java.lang.Boolean', label: 'Boolean' },
];

/** "class java.lang.Boolean" → "Boolean" for the table. */
function shortClass(valueClass) {
  const s = String(valueClass ?? '');
  return s.split('.').pop() || '—';
}

const EMPTY_FORM = {
  preferenceKey: '',
  preferenceValue: '',
  valueClass: 'class java.lang.String',
  enrollment: true,
  connection: false,
  active: true,
  eudUid: '',
  assignAll: true,
  groups: [],
  priority: '500',
};

export default function Profiles() {
  const [profiles, setProfiles] = useState(null);
  const [allGroups, setAllGroups] = useState([]);
  const [allUsers, setAllUsers] = useState([]);
  // Preview-as-device: pick a user + optional device UID, see what they'd get.
  const [pvUser, setPvUser] = useState('');
  const [pvUid, setPvUid] = useState('');
  const [preview, setPreview] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [editingId, setEditingId] = useState(null);
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const confirm = useConfirm();

  const load = async () => {
    const p = await getProfiles();
    if (p) setProfiles(p);
  };

  useEffect(() => {
    load();
    // Profile targeting is by GROUP (team) membership — Access Control's
    // people-groups, not routing channels.
    getTeams().then((g) => {
      if (g) setAllGroups(g.map((x) => x.name).filter(Boolean));
    });
    getUsers().then((u) => {
      if (Array.isArray(u)) setAllUsers(u.map((x) => x.username || x.email).filter(Boolean));
    });
  }, []);

  const runPreview = async () => {
    const res = await previewProfiles({ username: pvUser || undefined, clientUid: pvUid.trim() || undefined });
    setPreview(res || { error: true });
  };

  const fileRef = useRef(null);

  const doExport = async () => {
    const data = await exportProfiles();
    if (!data) return;
    const blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = `fttak-profiles-${new Date().toISOString().slice(0, 10)}.json`;
    a.click();
    URL.revokeObjectURL(a.href);
  };

  const doImport = async (e) => {
    const file = e.target.files?.[0];
    e.target.value = ''; // allow re-selecting the same file
    if (!file) return;
    const text = await file.text();
    const replace = await confirm('Replace ALL existing profiles with the imported set?', { confirmLabel: 'Replace', cancelLabel: 'Add to existing' });
    const isJson = file.name.endsWith('.json') || text.trimStart().startsWith('{') || text.trimStart().startsWith('[');
    let body;
    if (isJson) {
      try {
        const parsed = JSON.parse(text);
        body = { profiles: Array.isArray(parsed) ? parsed : parsed.profiles, replace };
      } catch {
        setFeedback({ ok: false, msg: 'Import failed — not valid JSON.' });
        return;
      }
    } else {
      body = { pref: text, replace };
    }
    const res = await importProfiles(body);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Imported ${res.body?.imported ?? 0} entries${res.body?.replaced ? ' (replaced existing)' : ''}.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Import failed (HTTP ${res.status || '—'}).` });
    }
  };

  const toggleGroup = (name) =>
    setForm((f) => ({
      ...f,
      groups: f.groups.includes(name) ? f.groups.filter((g) => g !== name) : [...f.groups, name],
    }));

  const reset = () => {
    setForm(EMPTY_FORM);
    setEditingId(null);
  };

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const body = {
      ...form,
      eudUid: form.eudUid.trim() || null,
      priority: Math.max(0, Math.min(1000, Number(form.priority) || 500)),
      groups: form.assignAll ? [] : form.groups,
    };
    const res = editingId ? await updateProfile(editingId, body) : await createProfile(body);
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: editingId ? 'Entry updated.' : 'Entry created.' });
      reset();
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const startEdit = (p) => {
    setEditingId(p.id);
    setFeedback(null);
    // The edit form lives at the top of the page — bring it into view.
    document.querySelector('.admin__content')?.scrollTo({ top: 0, behavior: 'smooth' });
    setForm({
      preferenceKey: p.preferenceKey ?? '',
      preferenceValue: p.preferenceValue ?? '',
      valueClass: p.valueClass || 'class java.lang.String',
      enrollment: p.enrollment === true,
      connection: p.connection === true,
      active: p.active === true,
      eudUid: p.eudUid ?? '',
      assignAll: p.assignAll !== false,
      groups: p.groups ?? [],
      priority: String(p.priority ?? 500),
    });
  };

  const remove = async (p) => {
    if (!(await confirm(`Delete profile entry ${p.preferenceKey}?`))) return;
    await deleteProfile(p.id);
    if (editingId === p.id) reset();
    load();
  };

  const flagChip = (on, label) => (
    <span className={`chip ${on ? 'chip--brand' : 'chip--off'}`}>{label}</span>
  );

  const columns = [
    {
      key: 'preferenceKey',
      header: 'Key',
      render: (p) => <span className="data-table__mono">{p.preferenceKey}</span>,
    },
    {
      key: 'preferenceValue',
      header: 'Value',
      render: (p) => (
        <span className="data-table__mono" title={p.preferenceValue}>
          {String(p.preferenceValue ?? '—').length > 40
            ? `${String(p.preferenceValue).slice(0, 40)}…`
            : p.preferenceValue ?? '—'}
        </span>
      ),
    },
    { key: 'valueClass', header: 'Class', render: (p) => shortClass(p.valueClass) },
    {
      key: 'flags',
      header: 'Applies',
      render: (p) => (
        <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          {flagChip(p.enrollment === true, 'enrollment')}
          {flagChip(p.connection === true, 'connection')}
          <span className={`chip ${p.active === true ? 'chip--ok' : 'chip--off'}`}>
            {p.active === true ? 'active' : 'inactive'}
          </span>
        </div>
      ),
    },
    {
      key: 'assignment',
      header: 'Assigned to',
      render: (p) =>
        p.eudUid ? (
          <span className="data-table__mono" title="Single device">{p.eudUid}</span>
        ) : p.assignAll === false && (p.groups ?? []).length > 0 ? (
          <div style={{ display: 'flex', gap: 4, flexWrap: 'wrap' }}>
            {p.groups.map((g) => <span key={g} className="chip chip--brand">{g}</span>)}
          </div>
        ) : (
          'All'
        ),
    },
    {
      key: 'priority',
      header: 'Priority',
      num: true,
      render: (p) => {
        const pr = p.priority ?? 500;
        return <span title="0 wins conflicts" style={pr === 0 ? { color: 'var(--brand)', fontWeight: 700 } : undefined}>{pr}</span>;
      },
    },
    { key: 'publishTime', header: 'Published', render: (p) => dateTime(p.publishTime) },
    {
      key: 'actions',
      header: '',
      render: (p) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => startEdit(p)}>
            Edit
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(p)}>
            Delete
          </button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Device Profiles</h1>
        <div className="page-head__sub">Preferences pushed to TAK devices</div>
      </div>

      <Panel title={editingId ? 'Edit Profile Entry' : 'New Profile Entry'}>
        <p className="panel__note">
          Preference entries pushed to devices in the enrollment profile and/or on every
          connection.
        </p>
        <form className="form" onSubmit={submit}>
          <Field
            label="Preference key"
            value={form.preferenceKey}
            onChange={(v) => setForm({ ...form, preferenceKey: v })}
            placeholder="displayRed"
            required
          />
          <Field
            label="Preference value"
            value={form.preferenceValue}
            onChange={(v) => setForm({ ...form, preferenceValue: v })}
            placeholder="true"
            required
          />
          <SelectField
            label="Value class"
            value={form.valueClass}
            onChange={(v) => setForm({ ...form, valueClass: v })}
            options={VALUE_CLASSES}
          />
          <Field
            label="Device UID (optional — blank = all devices)"
            value={form.eudUid}
            onChange={(v) => setForm({ ...form, eudUid: v })}
            placeholder="ANDROID-123…"
          />
          <CheckField
            label="Assign to all groups"
            checked={form.assignAll}
            onChange={(v) => setForm({ ...form, assignAll: v })}
          />
          {!form.assignAll && (
            <div className="field">
              <span className="field__label">Target groups (member of any)</span>
              <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 4 }}>
                {allGroups.length === 0 && <span className="panel__note">No groups defined yet.</span>}
                {allGroups.map((g) => (
                  <label key={g} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, cursor: 'pointer' }}>
                    <input type="checkbox" checked={form.groups.includes(g)} onChange={() => toggleGroup(g)} />
                    {g}
                  </label>
                ))}
              </div>
            </div>
          )}
          <Field
            label="Priority (0–1000 · 0 wins conflicts · default 500)"
            type="number"
            value={form.priority}
            onChange={(v) => setForm({ ...form, priority: v })}
            placeholder="500"
          />
          <CheckField
            label="Apply at enrollment"
            checked={form.enrollment}
            onChange={(v) => setForm({ ...form, enrollment: v })}
          />
          <CheckField
            label="Apply on every connection"
            checked={form.connection}
            onChange={(v) => setForm({ ...form, connection: v })}
          />
          <CheckField
            label="Active"
            checked={form.active}
            onChange={(v) => setForm({ ...form, active: v })}
          />
          <div className="form-actions">
            <button
              className="btn"
              type="submit"
              disabled={busy || !form.preferenceKey.trim() || !form.preferenceValue.trim()}
            >
              {busy ? 'Saving…' : editingId ? 'Save Entry' : 'Create Entry'}
            </button>
            {editingId && (
              <button type="button" className="btn btn--ghost" onClick={reset}>
                Cancel
              </button>
            )}
            {feedback && (
              <span
                className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}
              >
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="Preview Delivery">
        <p className="panel__note">
          See exactly which preference entries a device would receive — the same group /
          priority / device selection the enrollment &amp; connection endpoints run.
        </p>
        <div className="form" style={{ display: 'flex', gap: 12, alignItems: 'flex-end', flexWrap: 'wrap' }}>
          <SelectField
            label="As user"
            value={pvUser}
            onChange={setPvUser}
            options={[{ value: '', label: '— anonymous —' }, ...allUsers.map((u) => ({ value: u, label: u }))]}
          />
          <Field label="Device UID (optional)" value={pvUid} onChange={setPvUid} placeholder="ANDROID-123…" />
          <button type="button" className="btn" onClick={runPreview}>
            Preview
          </button>
        </div>

        {preview && !preview.error && (
          <div style={{ marginTop: 14 }}>
            <p className="note">
              Resolved groups:{' '}
              {preview.groups?.length
                ? preview.groups.map((g) => <span key={g} className="chip chip--brand" style={{ marginRight: 4 }}>{g}</span>)
                : <em>none (only “all” profiles apply)</em>}
            </p>
            {['enrollment', 'connection'].map((mode) => (
              <div key={mode} style={{ marginTop: 10 }}>
                <div className="page-head__sub" style={{ textTransform: 'uppercase', letterSpacing: 1, marginBottom: 4 }}>
                  {mode} · {(preview[mode] ?? []).filter((r) => r.wins).length} effective
                </div>
                {(preview[mode] ?? []).length === 0 ? (
                  <p className="note"><em>No entries delivered.</em></p>
                ) : (
                  <DataTable
                    columns={[
                      { key: 'key', header: 'Key', render: (r) => <span className="data-table__mono" style={r.wins ? undefined : { opacity: 0.4, textDecoration: 'line-through' }}>{r.key}</span> },
                      { key: 'value', header: 'Value', render: (r) => <span className="data-table__mono" style={r.wins ? undefined : { opacity: 0.4 }}>{r.value}</span> },
                      { key: 'scope', header: 'Scope', render: (r) => <span className="chip chip--brand">{r.scope}</span> },
                      { key: 'priority', header: 'Prio', num: true, render: (r) => r.priority },
                      { key: 'wins', header: '', render: (r) => (r.wins ? <span className="chip chip--ok">delivered</span> : <span className="chip chip--off" title="overridden by a higher-priority entry for the same key">overridden</span>) },
                    ]}
                    rows={preview[mode]}
                    empty=""
                  />
                )}
              </div>
            ))}
          </div>
        )}
      </Panel>

      <Panel
        title={`Profile Entries · ${profiles?.length ?? 0}`}
        actions={
          <div style={{ display: 'flex', gap: 8 }}>
            <button type="button" className="btn btn--ghost btn--sm" onClick={doExport}>
              Export
            </button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => fileRef.current?.click()}>
              Import
            </button>
            <input
              ref={fileRef}
              type="file"
              accept=".json,.pref,.xml,application/json,text/xml"
              style={{ display: 'none' }}
              onChange={doImport}
            />
          </div>
        }
      >
        <DataTable columns={columns} rows={profiles} empty="No profile entries yet." />
      </Panel>
    </>
  );
}
