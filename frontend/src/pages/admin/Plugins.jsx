// Plugins: the server's plugin system. Built-in default plugins (AIS feed,
// Claude assistant) ship with the server and are removable; additional plugins
// install from a .zip bundle (plugin.json manifest + assemblies). Toggling
// starts/stops a plugin live; rows link to the plugin's settings page.
//   GET    /api/plugins
//   POST   /api/plugins/upload           (multipart .zip)
//   GET    /api/plugins/{id}/download    (uploaded plugins: re-zipped bundle)
//   POST   /api/plugins/{id}/toggle
//   POST   /api/plugins/{id}/install     (re-add a removed built-in)
//   DELETE /api/plugins/{id}

import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getPlugins, togglePlugin, restartPlugin, removePlugin, installPlugin, uploadPlugin, downloadPlugin } from '../../api.js';

export default function Plugins() {
  const [plugins, setPlugins] = useState(null);
  const [feedback, setFeedback] = useState(null);
  const [busyId, setBusyId] = useState(null);
  const [uploading, setUploading] = useState(false);
  const fileRef = useRef(null);
  const confirm = useConfirm();

  const load = async () => {
    const p = await getPlugins();
    if (p) setPlugins(p);
  };

  useEffect(() => {
    load();
  }, []);

  const run = async (id, action) => {
    setBusyId(id);
    setFeedback(null);
    const res = await action();
    if (res && !res.ok) {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
    await load();
    setBusyId(null);
  };

  const upload = async (file) => {
    if (!file) return;
    setUploading(true);
    setFeedback(null);
    const res = await uploadPlugin(file);
    setUploading(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Installed ${res.body?.name || res.body?.installed} v${res.body?.version || ''}.` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Upload failed (HTTP ${res.status || '—'}).` });
    }
    if (fileRef.current) fileRef.current.value = '';
  };

  const active = plugins?.filter((p) => !p.removed) ?? null;
  const removed = plugins?.filter((p) => p.removed) ?? [];

  const columns = [
    {
      key: 'name',
      header: 'Name',
      render: (p) => (
        <Link to={`/admin/plugins/${encodeURIComponent(p.id)}`} className="data-table__mono">
          {p.name}
        </Link>
      ),
    },
    { key: 'version', header: 'Version', render: (p) => <span className="data-table__mono">{p.version || '—'}</span> },
    {
      key: 'origin',
      header: 'Origin',
      render: (p) => (
        <span className={`chip ${p.builtIn ? 'chip--brand' : 'chip--blue'}`}>
          {p.builtIn ? 'BUILT-IN' : 'UPLOADED'}
        </span>
      ),
    },
    { key: 'description', header: 'Description', render: (p) => p.description || '—' },
    {
      key: 'state',
      header: 'State',
      render: (p) => (
        <span
          className={`chip ${p.running ? 'chip--ok' : p.lastError ? 'chip--warn' : p.enabled ? 'chip--warn' : 'chip--off'}`}
          title={p.lastError || undefined}
        >
          <span className="chip__dot" />
          {p.running ? 'RUNNING' : p.lastError ? 'FAILED' : p.enabled ? 'STARTING' : 'DISABLED'}
        </span>
      ),
    },
    {
      key: 'actions',
      header: '',
      render: (p) => (
        <span style={{ display: 'inline-flex', gap: 8 }}>
          {!p.builtIn && (
            <button
              type="button"
              className="toggle-btn toggle-btn--off"
              disabled={busyId === p.id}
              onClick={async () => {
                setFeedback(null);
                const ok = await downloadPlugin(p.id, `${p.id}-${p.version || 'bundle'}.zip`);
                if (!ok) setFeedback({ ok: false, msg: `Download of ${p.name} failed.` });
              }}
            >
              Download
            </button>
          )}
          <button
            type="button"
            className={`toggle-btn ${p.enabled ? 'toggle-btn--on' : 'toggle-btn--off'}`}
            disabled={busyId === p.id}
            onClick={() => run(p.id, () => togglePlugin(p.id))}
          >
            {busyId === p.id ? '…' : p.enabled ? (p.running ? 'Disable' : p.lastError ? 'Retry' : 'Disable') : 'Enable'}
          </button>
          {p.enabled && (
            <button
              type="button"
              className="toggle-btn toggle-btn--off"
              disabled={busyId === p.id}
              onClick={() => run(p.id, () => restartPlugin(p.id))}
            >
              {busyId === p.id ? '…' : 'Restart'}
            </button>
          )}
          <button
            type="button"
            className="toggle-btn toggle-btn--off"
            disabled={busyId === p.id}
            onClick={async () => {
              const what = p.builtIn
                ? `Remove ${p.name}? It stops and disappears from this list; you can re-add it below.`
                : `Remove ${p.name}? Its uploaded files are deleted.`;
              if (await confirm(what)) run(p.id, () => removePlugin(p.id));
            }}
          >
            Remove
          </button>
        </span>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Plugins</h1>
        <div className="page-head__sub">Built-in defaults &amp; uploaded .zip bundles</div>
      </div>

      <Panel title="Install Plugin">
        <div className="form" style={{ alignItems: 'center' }}>
          <input
            ref={fileRef}
            type="file"
            accept=".zip"
            style={{ display: 'none' }}
            onChange={(e) => upload(e.target.files?.[0])}
          />
          <div className="form-actions">
            <button className="btn" type="button" disabled={uploading} onClick={() => fileRef.current?.click()}>
              {uploading ? 'Installing…' : 'Upload plugin .zip'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
          <div className="page-head__sub">
            A bundle is a .zip containing <span className="data-table__mono">plugin.json</span> (id, name, version,
            entryAssembly, entryType, sha256) plus the plugin assemblies. Uploaded code runs with full server
            privileges — install only bundles you trust.
          </div>
        </div>
      </Panel>

      <Panel title={`Plugins · ${active?.length ?? 0}`}>
        <DataTable columns={columns} rows={active} empty="No plugins installed." />
      </Panel>

      {removed.length > 0 && (
        <Panel title="Removed built-ins">
          <DataTable
            columns={[
              { key: 'name', header: 'Name', render: (p) => <span className="data-table__mono">{p.name}</span> },
              { key: 'description', header: 'Description', render: (p) => p.description || '—' },
              {
                key: 'actions',
                header: '',
                render: (p) => (
                  <button
                    type="button"
                    className="toggle-btn toggle-btn--on"
                    disabled={busyId === p.id}
                    onClick={() => run(p.id, () => installPlugin(p.id))}
                  >
                    {busyId === p.id ? '…' : 'Re-add'}
                  </button>
                ),
              },
            ]}
            rows={removed}
            empty=""
          />
        </Panel>
      )}
    </>
  );
}
