// Per-plugin settings page, rendered from the plugin's declarative settings
// schema — so uploaded .zip plugins get a settings UI without shipping any
// frontend code. Password fields are write-only: the server returns a mask and
// keeps the stored secret when the mask is saved back unchanged.
//   GET /api/plugins/{id}/settings   -> { schema: [{key,label,type,…}], values }
//   PUT /api/plugins/{id}/settings   (admin)
//   GET /api/plugins/{id}/status     -> { running, lastError, status }

import { useEffect, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import Panel from '../../components/Panel.jsx';
import { Field, TextAreaField, CheckField, SelectField } from '../../components/Field.jsx';
import { getPluginSettings, savePluginSettings, getPluginStatus, getPlugins, restartPlugin } from '../../api.js';

export default function PluginDetail() {
  const { id } = useParams();
  const [meta, setMeta] = useState(null);
  const [schema, setSchema] = useState(null);
  const [values, setValues] = useState({});
  const [status, setStatus] = useState(null);
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const [restarting, setRestarting] = useState(false);
  const [restartMsg, setRestartMsg] = useState(null);

  const restart = async () => {
    setRestarting(true);
    setRestartMsg(null);
    const res = await restartPlugin(id);
    // The response carries running/lastError; refresh the chip right away
    // instead of waiting for the 5s poll.
    const s = await getPluginStatus(id);
    if (s) setStatus(s);
    if (res && !res.ok) {
      setRestartMsg(res.body?.error || `Restart failed (HTTP ${res.status || '—'}).`);
    }
    setRestarting(false);
  };

  useEffect(() => {
    let live = true;
    (async () => {
      const [settings, plugins] = await Promise.all([getPluginSettings(id), getPlugins()]);
      if (!live) return;
      if (settings) {
        setSchema(settings.schema || []);
        setValues(settings.values || {});
      }
      setMeta(plugins?.find((p) => p.id === id) || null);
    })();

    const poll = async () => {
      const s = await getPluginStatus(id);
      if (live && s) setStatus(s);
    };
    poll();
    const timer = setInterval(poll, 5000);
    return () => {
      live = false;
      clearInterval(timer);
    };
  }, [id]);

  const set = (key, v) => setValues((prev) => ({ ...prev, [key]: v }));

  const save = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    // Coerce by declared type so the server stores proper JSON values.
    const body = {};
    for (const field of schema || []) {
      const v = values[field.key];
      if (v === undefined) continue;
      if (field.type === 'number') {
        const n = Number(v);
        if (!Number.isNaN(n)) body[field.key] = n;
      } else if (field.type === 'boolean') {
        body[field.key] = Boolean(v);
      } else {
        body[field.key] = v;
      }
    }
    const res = await savePluginSettings(id, body);
    setBusy(false);
    setFeedback(
      res.ok
        ? { ok: true, msg: 'Settings saved — applied live.' }
        : { ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` },
    );
  };

  const fieldValue = (field) => {
    const v = values[field.key];
    if (v !== undefined && v !== null) return v;
    if (field.type === 'boolean') return (field.default || '').toLowerCase() === 'true';
    return field.default ?? '';
  };

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">{meta?.name || id}</h1>
        <div className="page-head__sub">
          <Link to="/admin/plugins">Plugins</Link> · v{meta?.version || '—'}
          {meta?.author ? ` · ${meta.author}` : ''} {meta?.builtIn ? ' · built-in' : ' · uploaded'}
        </div>
      </div>

      <Panel title="Status">
        <div className="form">
          <span className={`chip ${status?.running ? 'chip--ok' : 'chip--off'}`}>
            <span className="chip__dot" />
            {status?.running ? 'RUNNING' : 'STOPPED'}
          </span>
          {meta?.enabled && !meta?.removed && (
            <div className="form-actions">
              <button type="button" className="toggle-btn toggle-btn--off" disabled={restarting} onClick={restart}>
                {restarting ? 'Restarting…' : 'Restart plugin'}
              </button>
              {restartMsg && <span className="form-feedback form-feedback--error">{restartMsg}</span>}
            </div>
          )}
          {status?.lastError && (
            <span className="form-feedback form-feedback--error">{status.lastError}</span>
          )}
          {status?.status && (
            <pre className="data-table__mono" style={{ margin: 0, whiteSpace: 'pre-wrap' }}>
              {JSON.stringify(status.status, null, 2)}
            </pre>
          )}
        </div>
      </Panel>

      <Panel title="Settings">
        {!schema ? (
          <div className="page-head__sub">Loading…</div>
        ) : schema.length === 0 ? (
          <div className="page-head__sub">This plugin has no settings.</div>
        ) : (
          <form className="form" onSubmit={save}>
            {schema.map((field) => {
              const common = { key: field.key, label: field.label, placeholder: field.placeholder || field.default };
              if (field.type === 'boolean') {
                return (
                  <CheckField
                    key={field.key}
                    label={field.label}
                    checked={Boolean(fieldValue(field))}
                    onChange={(v) => set(field.key, v)}
                  />
                );
              }
              if (field.type === 'textarea') {
                return (
                  <TextAreaField
                    {...common}
                    value={String(fieldValue(field))}
                    onChange={(v) => set(field.key, v)}
                  />
                );
              }
              if (field.type === 'select') {
                const opts = String(field.options || '')
                  .split(',')
                  .map((o) => o.trim())
                  .filter(Boolean)
                  .map((o) => ({ value: o, label: o }));
                return (
                  <SelectField
                    {...common}
                    value={String(fieldValue(field))}
                    onChange={(v) => set(field.key, v)}
                    options={opts}
                  />
                );
              }
              return (
                <Field
                  {...common}
                  type={field.type === 'password' ? 'password' : field.type === 'number' ? 'number' : 'text'}
                  value={String(fieldValue(field))}
                  onChange={(v) => set(field.key, v)}
                />
              );
            })}
            {schema.some((f) => f.help) && (
              <div className="page-head__sub" style={{ gridColumn: '1 / -1' }}>
                {schema.filter((f) => f.help).map((f) => (
                  <div key={f.key}>
                    <strong>{f.label}:</strong> {f.help}
                  </div>
                ))}
              </div>
            )}
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy}>
                {busy ? 'Saving…' : 'Save settings'}
              </button>
              {feedback && (
                <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                  {feedback.msg}
                </span>
              )}
            </div>
          </form>
        )}
      </Panel>
    </>
  );
}
