// Packages: APKs served to ATAK's app manager via the built-in update server
// (product.infz).
//   GET    /api/packages
//   POST   /api/packages/upload   (multipart: apk, name, packageName, version,
//          + optional platform/pluginType/revisionCode/description/
//            osRequirement/takPrereq/atakVersion/installOn*/icon)
//   DELETE /api/packages/manage/{id}

import { useEffect, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { CheckField, Field } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getPackages, uploadPackage, deletePackage } from '../../api.js';
import { dateTime, humanBytes, truncateHash } from '../../format.js';

const EMPTY_FORM = {
  name: '',
  packageName: '',
  version: '',
  platform: '',
  pluginType: '',
  revisionCode: '',
  description: '',
  osRequirement: '',
  takPrereq: '',
  atakVersion: '',
  installOnEnrollment: false,
  installOnConnection: false,
};

export default function Packages() {
  const [packages, setPackages] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [apk, setApk] = useState(null);
  const [icon, setIcon] = useState(null);
  const [advanced, setAdvanced] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const apkRef = useRef(null);
  const iconRef = useRef(null);
  const confirm = useConfirm();

  const load = async () => {
    const p = await getPackages();
    if (p) setPackages(p);
  };

  useEffect(() => {
    load();
  }, []);

  const set = (key) => (v) => setForm((f) => ({ ...f, [key]: v }));

  const submit = async (e) => {
    e.preventDefault();
    if (!apk) return;
    setBusy(true);
    setFeedback(null);
    const res = await uploadPackage({ ...form, apk, icon });
    setBusy(false);
    if (res.ok) {
      setFeedback({
        ok: true,
        msg: `Uploaded ${form.name} ${form.version} (${truncateHash(res.body?.apkHash)}).`,
      });
      setForm(EMPTY_FORM);
      setApk(null);
      setIcon(null);
      if (apkRef.current) apkRef.current.value = '';
      if (iconRef.current) iconRef.current.value = '';
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Upload failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (p) => {
    if (!(await confirm(`Delete package ${p.name} ${p.version} from the update server?`))) return;
    await deletePackage(p.id);
    load();
  };

  const columns = [
    { key: 'name', header: 'Name', render: (p) => <span className="data-table__mono">{p.name}</span> },
    {
      key: 'packageName',
      header: 'Package',
      render: (p) => <span className="data-table__mono">{p.packageName}</span>,
    },
    { key: 'version', header: 'Version', render: (p) => p.version || '—' },
    {
      key: 'pluginType',
      header: 'Type',
      render: (p) => (p.pluginType ? <span className="chip chip--brand">{p.pluginType}</span> : '—'),
    },
    { key: 'fileSize', header: 'Size', num: true, render: (p) => humanBytes(p.fileSize) },
    {
      key: 'apkHash',
      header: 'Hash',
      render: (p) => (
        <span className="data-table__mono" title={p.apkHash}>
          {truncateHash(p.apkHash)}
        </span>
      ),
    },
    {
      key: 'install',
      header: 'Install',
      render: (p) => (
        <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          <span className={`chip ${p.installOnEnrollment ? 'chip--brand' : 'chip--off'}`}>
            enrollment
          </span>
          <span className={`chip ${p.installOnConnection ? 'chip--brand' : 'chip--off'}`}>
            connection
          </span>
        </div>
      ),
    },
    { key: 'publishTime', header: 'Published', render: (p) => dateTime(p.publishTime) },
    {
      key: 'actions',
      header: '',
      render: (p) => (
        <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(p)}>
          Delete
        </button>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Packages</h1>
        <div className="page-head__sub">ATAK update server · plugin &amp; app APKs</div>
      </div>

      <Panel title="Upload Package">
        <p className="panel__note">
          APKs served to ATAK&apos;s app manager via the built-in update server (product.infz).
        </p>
        <form className="form" onSubmit={submit}>
          <label className="field">
            <span className="field__label">APK file</span>
            <input
              ref={apkRef}
              className="field__input"
              type="file"
              accept=".apk"
              onChange={(e) => setApk(e.target.files?.[0] ?? null)}
            />
          </label>
          <Field
            label="Name"
            value={form.name}
            onChange={set('name')}
            placeholder="DataSync"
            required
          />
          <Field
            label="Package name"
            value={form.packageName}
            onChange={set('packageName')}
            placeholder="com.atakmap.app.datasync"
            required
          />
          <Field
            label="Version"
            value={form.version}
            onChange={set('version')}
            placeholder="5.1.0"
            required
          />
          <CheckField
            label="Install on enrollment"
            checked={form.installOnEnrollment}
            onChange={set('installOnEnrollment')}
          />
          <CheckField
            label="Install on connection"
            checked={form.installOnConnection}
            onChange={set('installOnConnection')}
          />

          {advanced && (
            <>
              <Field
                label="Platform"
                value={form.platform}
                onChange={set('platform')}
                placeholder="Android"
              />
              <Field
                label="Plugin type"
                value={form.pluginType}
                onChange={set('pluginType')}
                placeholder="plugin"
              />
              <Field
                label="Revision code"
                value={form.revisionCode}
                onChange={set('revisionCode')}
                placeholder="51"
              />
              <Field
                label="ATAK version"
                value={form.atakVersion}
                onChange={set('atakVersion')}
                placeholder="5.1.0.CIV"
              />
              <Field
                label="OS requirement"
                value={form.osRequirement}
                onChange={set('osRequirement')}
                placeholder="21"
              />
              <Field
                label="TAK prerequisite"
                value={form.takPrereq}
                onChange={set('takPrereq')}
                placeholder="plugin-api-5.1.0"
              />
              <Field
                label="Description"
                value={form.description}
                onChange={set('description')}
                placeholder="Team data synchronisation plugin"
                wide
              />
              <label className="field">
                <span className="field__label">Icon (optional)</span>
                <input
                  ref={iconRef}
                  className="field__input"
                  type="file"
                  accept="image/*"
                  onChange={(e) => setIcon(e.target.files?.[0] ?? null)}
                />
              </label>
            </>
          )}

          <div className="form-actions">
            <button
              className="btn"
              type="submit"
              disabled={
                busy ||
                !apk ||
                !form.name.trim() ||
                !form.packageName.trim() ||
                !form.version.trim()
              }
            >
              {busy ? 'Uploading…' : 'Upload Package'}
            </button>
            <button type="button" className="btn btn--ghost" onClick={() => setAdvanced((v) => !v)}>
              {advanced ? 'Hide advanced' : 'Advanced options'}
            </button>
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

      <Panel title={`Packages · ${packages?.length ?? 0}`}>
        <DataTable columns={columns} rows={packages} empty="No packages on the update server." />
      </Panel>
    </>
  );
}
