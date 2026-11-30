// Data Packages: upload a real file (hash/size/mime computed server-side),
// build a multi-file package, list / download stored packages, and explore a
// package's zip tree with per-entry downloads.
//   POST /api/datapackages/upload   (multipart: file, group)
//   POST /api/datapackages/build    (multipart: name, file[], hashes[])
//   GET  /api/datapackages
//   GET  /api/datapackages/{id}/download
//   GET  /api/datapackages/{id}/contents
//   GET  /api/datapackages/{id}/entry?path=…

import { useEffect, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
/** Multi-select team/group picker (checkbox list). Empty selection = public. */
function GroupPicker({ label, groups, selected, onToggle }) {
  return (
    <div className="field">
      <span className="field__label">{label}</span>
      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', paddingTop: 4 }}>
        {groups.length === 0 && <span className="panel__note">No teams defined — package will be public.</span>}
        {groups.map((g) => (
          <label key={g.name} style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 13, cursor: 'pointer' }}>
            <input type="checkbox" checked={selected.includes(g.name)} onChange={() => onToggle(g.name)} />
            {g.name}
          </label>
        ))}
      </div>
      <span className="panel__note" style={{ paddingTop: 4 }}>
        {selected.length === 0 ? 'Public — visible to every device.' : `Visible to: ${selected.join(', ')}`}
      </span>
    </div>
  );
}
import {
  getDataPackages,
  getTeams,
  getMapSources,
  uploadDataPackage,
  buildDataPackage,
  downloadDataPackage,
  getDataPackageContents,
  downloadDataPackageEntry,
  updateDataPackage,
  deleteDataPackage,
} from '../../api.js';
import { Field } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { dateTime, humanBytes, truncateHash } from '../../format.js';

export default function DataPackages() {
  const confirm = useConfirm();
  const [packages, setPackages] = useState(null);
  const [groups, setGroups] = useState([]);
  const [selGroups, setSelGroups] = useState([]); // teams the upload is scoped to; empty = public
  const [file, setFile] = useState(null);
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const fileRef = useRef(null);

  // Builder
  const [buildName, setBuildName] = useState('');
  const [buildFiles, setBuildFiles] = useState([]);
  const [mapSources, setMapSources] = useState([]);
  const [buildSourceIds, setBuildSourceIds] = useState([]); // selected map-source ids
  const [buildBusy, setBuildBusy] = useState(false);
  const [buildFeedback, setBuildFeedback] = useState(null);
  const buildRef = useRef(null);

  // Explorer: the expanded package id + its fetched contents.
  const [openId, setOpenId] = useState(null);
  const [contents, setContents] = useState(null); // { entries } | null while loading

  // Row edit: rename / re-scope a stored package.
  const [editing, setEditing] = useState(null); // { id, name, group }

  const load = async () => {
    // "Group" here means a people-group (team) from Access Control — not a
    // routing channel, which is what the raw store would list.
    const [p, g, ms] = await Promise.all([getDataPackages(), getTeams(), getMapSources()]);
    if (p) setPackages(p);
    if (g) setGroups(g);
    if (ms) setMapSources(ms);
  };

  useEffect(() => {
    load();
  }, []);

  const toggleUpload = (name) =>
    setSelGroups((prev) => (prev.includes(name) ? prev.filter((n) => n !== name) : [...prev, name]));

  const toggleEdit = (name) =>
    setEditing((prev) => {
      const cur = prev.groups || [];
      return { ...prev, groups: cur.includes(name) ? cur.filter((n) => n !== name) : [...cur, name] };
    });

  const submit = async (e) => {
    e.preventDefault();
    if (!file) return;
    setBusy(true);
    setFeedback(null);
    const res = await uploadDataPackage(file, selGroups);
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Uploaded ${res.body?.name} (${humanBytes(res.body?.sizeBytes)}).` });
      setFile(null);
      if (fileRef.current) fileRef.current.value = '';
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Upload failed (HTTP ${res.status || '—'}).` });
    }
  };

  const build = async (e) => {
    e.preventDefault();
    if (!buildName.trim() || (buildFiles.length === 0 && buildSourceIds.length === 0)) return;
    setBuildBusy(true);
    setBuildFeedback(null);
    const res = await buildDataPackage({
      name: buildName.trim(),
      files: buildFiles,
      mapSourceIds: buildSourceIds,
    });
    setBuildBusy(false);
    if (res.ok) {
      const bits = [];
      if (buildFiles.length) bits.push(`${buildFiles.length} files`);
      if (buildSourceIds.length) bits.push(`${buildSourceIds.length} map sources`);
      setBuildFeedback({ ok: true, msg: `Built ${res.body?.name || buildName} (${bits.join(' + ') || 'empty'}).` });
      setBuildName('');
      setBuildFiles([]);
      setBuildSourceIds([]);
      if (buildRef.current) buildRef.current.value = '';
      load();
    } else {
      setBuildFeedback({ ok: false, msg: res.body?.error || `Build failed (HTTP ${res.status || '—'}).` });
    }
  };

  const saveEdit = async (e) => {
    e.preventDefault();
    const res = await updateDataPackage(editing.id, {
      name: editing.name,
      groups: editing.groups || [],
      installOnEnrollment: !!editing.installOnEnrollment,
      installOnConnection: !!editing.installOnConnection,
    });
    if (res.ok) {
      setFeedback({ ok: true, msg: `Package ${editing.name} updated.` });
      setEditing(null);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Update failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (p) => {
    if (!(await confirm(`Delete data package ${p.name}?`))) return;
    const res = await deleteDataPackage(p.id);
    if (res.ok) {
      if (openId === p.id) {
        setOpenId(null);
        setContents(null);
      }
      if (editing?.id === p.id) setEditing(null);
      setFeedback({ ok: true, msg: `Package ${p.name} deleted.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Delete failed (HTTP ${res.status || '—'}).` });
    }
  };

  const explore = async (p) => {
    if (openId === p.id) {
      setOpenId(null);
      setContents(null);
      return;
    }
    setOpenId(p.id);
    setContents(null);
    const res = await getDataPackageContents(p.id);
    setContents(res.ok
      ? (res.body ?? { entries: [] })
      : { error: res.body?.error || `HTTP ${res.status || '—'}` });
  };

  const columns = [
    { key: 'name', header: 'Name', render: (p) => <span className="data-table__mono">{p.name}</span> },
    { key: 'hash', header: 'Hash', render: (p) => <span className="data-table__mono" title={p.hash}>{truncateHash(p.hash)}</span> },
    { key: 'sizeBytes', header: 'Size', num: true, render: (p) => humanBytes(p.sizeBytes) },
    { key: 'mimeType', header: 'Type', render: (p) => <span className="data-table__mono">{p.mimeType || '—'}</span> },
    {
      key: 'group',
      header: 'Groups',
      render: (p) => {
        const gs = (p.groups && p.groups.length ? p.groups : (p.group ? [p.group] : []));
        return gs.length
          ? <span style={{ display: 'flex', flexWrap: 'wrap', gap: 4 }}>{gs.map((g) => <span key={g} className="chip chip--brand">{g}</span>)}</span>
          : '—';
      },
    },
    {
      key: 'autoinstall',
      header: 'Auto-install',
      render: (p) => {
        const tags = [];
        if (p.installOnEnrollment) tags.push('enroll');
        if (p.installOnConnection) tags.push('connect');
        return tags.length
          ? <span style={{ display: 'flex', flexWrap: 'wrap', gap: 4 }}>{tags.map((t) => <span key={t} className="chip chip--brand">{t}</span>)}</span>
          : '—';
      },
    },
    { key: 'createdAt', header: 'Created', render: (p) => dateTime(p.createdAt) },
    {
      key: 'actions',
      header: '',
      render: (p) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => explore(p)}>
            {openId === p.id ? 'Close' : 'Explore'}
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => downloadDataPackage(p.id, p.name)}>
            Download
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() => setEditing({
              id: p.id,
              name: p.name || '',
              groups: p.groups && p.groups.length ? [...p.groups] : (p.group ? [p.group] : []),
              installOnEnrollment: !!p.installOnEnrollment,
              installOnConnection: !!p.installOnConnection,
            })}
          >
            Edit
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(p)}>
            Delete
          </button>
        </div>
      ),
    },
  ];

  const openPackage = (packages ?? []).find((p) => p.id === openId);

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Data Packages</h1>
        <div className="page-head__sub">Hash-addressed content &amp; manifests</div>
      </div>

      <Panel title="Upload Data Package">
        <form className="form" onSubmit={submit}>
          <label className="field">
            <span className="field__label">File</span>
            <input
              ref={fileRef}
              className="field__input"
              type="file"
              onChange={(e) => setFile(e.target.files?.[0] ?? null)}
            />
          </label>
          <GroupPicker
            label="Groups (RBAC scope)"
            groups={groups}
            selected={selGroups}
            onToggle={toggleUpload}
          />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !file}>
              {busy ? 'Uploading…' : 'Upload Package'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="Build Data Package">
        <p className="panel__note">
          Bundle files and/or map sources into one hash-addressed package (.zip) with a manifest.
        </p>
        <form className="form" onSubmit={build}>
          <label className="field">
            <span className="field__label">Name</span>
            <input
              className="field__input"
              value={buildName}
              onChange={(e) => setBuildName(e.target.value)}
              placeholder="mission-bundle"
            />
          </label>
          <label className="field">
            <span className="field__label">Files</span>
            <input
              ref={buildRef}
              className="field__input"
              type="file"
              multiple
              onChange={(e) => setBuildFiles(Array.from(e.target.files ?? []))}
            />
          </label>
          {mapSources.length > 0 && (
            <label className="field">
              <span className="field__label">Map sources (bundle XML)</span>
              <select
                className="field__select"
                multiple
                size={Math.min(5, mapSources.length)}
                value={buildSourceIds}
                onChange={(e) => setBuildSourceIds(Array.from(e.target.selectedOptions, (o) => o.value))}
              >
                {mapSources.map((s) => (
                  <option key={s.id} value={s.id}>
                    {s.name}
                  </option>
                ))}
              </select>
            </label>
          )}
          <div className="form-actions">
            <button
              className="btn"
              type="submit"
              disabled={buildBusy || !buildName.trim() || (buildFiles.length === 0 && buildSourceIds.length === 0)}
            >
              {buildBusy ? 'Building…' : 'Build Package'}
            </button>
            {buildFeedback && (
              <span className={`form-feedback ${buildFeedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {buildFeedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      {editing && (
        <Panel title={`Edit Package · ${editing.name}`}>
          <form className="form" onSubmit={saveEdit}>
            <Field
              label="Name"
              value={editing.name}
              onChange={(v) => setEditing({ ...editing, name: v })}
              required
            />
            <GroupPicker
              label="Groups (RBAC scope)"
              groups={groups}
              selected={editing.groups || []}
              onToggle={toggleEdit}
            />
            <div style={{ marginTop: 4 }}>
              <div style={{ fontSize: 13, fontWeight: 600, marginBottom: 6 }}>Auto-install (device profile)</div>
              <label style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={!!editing.installOnEnrollment}
                  onChange={(e) => setEditing({ ...editing, installOnEnrollment: e.target.checked })}
                />
                Install on enrollment — pushed once in the profile ATAK fetches after cert enrollment
              </label>
              <label style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer', marginTop: 4 }}>
                <input
                  type="checkbox"
                  checked={!!editing.installOnConnection}
                  onChange={(e) => setEditing({ ...editing, installOnConnection: e.target.checked })}
                />
                Install on connection — pushed on connect, honouring ATAK&apos;s sync window
              </label>
            </div>
            <div className="form-actions">
              <button className="btn" type="submit" disabled={!editing.name.trim()}>
                Save Changes
              </button>
              <button className="btn btn--ghost" type="button" onClick={() => setEditing(null)}>
                Cancel
              </button>
            </div>
          </form>
        </Panel>
      )}

      <Panel title={`Data Packages · ${packages?.length ?? 0}`}>
        <DataTable columns={columns} rows={packages} empty="No data packages stored." />
      </Panel>

      {openId && (
        <Panel title={`Contents · ${openPackage?.name ?? '…'}`}>
          {contents == null ? (
            <div className="data-table__empty">Loading contents…</div>
          ) : contents.error ? (
            <div className="data-table__empty form-feedback--error">
              Cannot explore this package: {contents.error === 'not a valid zip'
                ? 'the stored file is not a valid zip archive.'
                : contents.error}
            </div>
          ) : (contents.entries ?? []).length === 0 ? (
            <div className="data-table__empty">No entries in this package.</div>
          ) : (
            <div className="data-table-wrap">
              <table className="data-table">
                <thead>
                  <tr>
                    <th>Path</th>
                    <th className="num">Size</th>
                    <th>Compressed</th>
                    <th />
                  </tr>
                </thead>
                <tbody>
                  {contents.entries.map((e) => (
                    <tr key={e.path}>
                      <td><span className="data-table__mono">{e.path}</span></td>
                      <td className="num">{humanBytes(e.size)}</td>
                      <td>{e.compressed ? 'yes' : 'no'}</td>
                      <td style={{ textAlign: 'right' }}>
                        <button
                          type="button"
                          className="btn btn--ghost btn--sm"
                          onClick={() => downloadDataPackageEntry(openId, e.path)}
                        >
                          Download
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </Panel>
      )}
    </>
  );
}
