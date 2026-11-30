// Certificate authority panel: CA status, a "generate client certificate" form
// (downloads the .p12 straight away), and the issued-cert ledger. Reused on the
// dashboard (compact) and the Certificates page (full table).

import { useEffect, useState } from 'react';
import Panel from './Panel.jsx';
import DataTable from './DataTable.jsx';
import { Field } from './Field.jsx';
import { getCerts, issueCert, revokeCert, unrevokeCert, revokeCerts, unrevokeCerts } from '../api.js';
import { dateTime } from '../format.js';

function downloadPfx(commonName, base64) {
  const bin = atob(base64);
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i += 1) bytes[i] = bin.charCodeAt(i);
  const url = URL.createObjectURL(new Blob([bytes], { type: 'application/x-pkcs12' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = `${commonName}.p12`;
  document.body.appendChild(a);
  a.click();
  a.remove();
  URL.revokeObjectURL(url);
}

const COLUMNS = [
  { key: 'commonName', header: 'Common Name', render: (c) => <span className="data-table__mono">{c.commonName}</span> },
  { key: 'serialNumber', header: 'Serial', render: (c) => <span className="data-table__mono">{(c.serialNumber || '').slice(0, 16)}</span> },
  { key: 'issuedAt', header: 'Issued', render: (c) => dateTime(c.issuedAt) },
  { key: 'notAfter', header: 'Expires', render: (c) => dateTime(c.notAfter) },
  {
    key: 'revoked',
    header: 'Status',
    render: (c) => <span className={`chip ${c.revoked ? 'chip--off' : 'chip--ok'}`}>{c.revoked ? 'revoked' : 'valid'}</span>,
  },
];

const infoRow = { display: 'flex', justifyContent: 'space-between', padding: '6px 0', borderBottom: '1px solid var(--border-panel)' };
const infoLabel = { color: 'var(--ink-muted)', fontFamily: 'var(--font-label), sans-serif', fontSize: 12, letterSpacing: '1px', textTransform: 'uppercase' };

export default function CertificatesPanel({ compact = false }) {
  const [data, setData] = useState(null);
  const [cn, setCn] = useState('');
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [selected, setSelected] = useState(() => new Set()); // serials ticked for mass actions

  const load = async () => {
    const d = await getCerts();
    if (d) setData(d);
  };

  useEffect(() => {
    load();
  }, []);

  const issue = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = await issueCert(cn.trim());
    setBusy(false);
    if (res.ok && res.body) {
      downloadPfx(res.body.commonName, res.body.pfxBase64);
      setFeedback({ ok: true, msg: `Issued ${res.body.commonName} — .p12 downloaded.` });
      setCn('');
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const toggleRevoke = async (c) => {
    if (!c.revoked && typeof window !== 'undefined'
      // eslint-disable-next-line no-alert
      && !window.confirm(`Revoke ${c.commonName}? This drops its live connection and blocks reconnection.`)) {
      return;
    }
    const res = await (c.revoked ? unrevokeCert : revokeCert)(c.serialNumber);
    if (res.ok) {
      const dropped = res.body?.connectionsDropped;
      if (!c.revoked && dropped > 0) {
        // eslint-disable-next-line no-alert
        window.alert(`Revoked — dropped ${dropped} live connection${dropped === 1 ? '' : 's'}.`);
      }
      load();
    } else {
      // eslint-disable-next-line no-alert
      window.alert(res.body?.error || 'Action failed.');
    }
  };

  const revokeColumn = {
    key: 'actions',
    header: '',
    render: (c) => (
      <button type="button" className="btn btn--ghost btn--sm" onClick={() => toggleRevoke(c)}>
        {c.revoked ? 'Restore' : 'Revoke'}
      </button>
    ),
  };

  // ---- multi-select for mass revoke/restore ----
  const rows = data?.issued ?? [];
  const allSelected = rows.length > 0 && rows.every((c) => selected.has(c.serialNumber));
  const someSelected = selected.size > 0 && !allSelected;

  const toggleOne = (serial) => setSelected((prev) => {
    const next = new Set(prev);
    if (next.has(serial)) next.delete(serial); else next.add(serial);
    return next;
  });
  const toggleAll = () => setSelected(allSelected ? new Set() : new Set(rows.map((c) => c.serialNumber)));

  const bulkRevoke = async () => {
    const serials = [...selected];
    // eslint-disable-next-line no-alert
    if (!window.confirm(`Revoke ${serials.length} certificate${serials.length === 1 ? '' : 's'}? This drops their live connections and blocks reconnection.`)) return;
    const res = await revokeCerts(serials);
    if (res.ok) {
      const dropped = res.body?.connectionsDropped ?? 0;
      // eslint-disable-next-line no-alert
      window.alert(`Revoked ${res.body?.revoked ?? serials.length} — dropped ${dropped} live connection${dropped === 1 ? '' : 's'}.`);
      setSelected(new Set());
      load();
    } else {
      // eslint-disable-next-line no-alert
      window.alert(res.body?.error || 'Mass revoke failed.');
    }
  };

  const bulkRestore = async () => {
    const res = await unrevokeCerts([...selected]);
    if (res.ok) { setSelected(new Set()); load(); }
    // eslint-disable-next-line no-alert
    else window.alert(res.body?.error || 'Mass restore failed.');
  };

  const selectColumn = {
    key: 'select',
    header: (
      <input
        type="checkbox"
        checked={allSelected}
        ref={(el) => { if (el) el.indeterminate = someSelected; }}
        onChange={toggleAll}
        aria-label="Select all certificates"
      />
    ),
    render: (c) => (
      <input
        type="checkbox"
        checked={selected.has(c.serialNumber)}
        onChange={() => toggleOne(c.serialNumber)}
        aria-label={`Select ${c.commonName}`}
      />
    ),
  };

  return (
    <Panel title="Certificate Authority">
      <div style={{ marginBottom: 16 }}>
        <div style={infoRow}>
          <span style={infoLabel}>Certificate authority</span>
          <b className="data-table__mono">{data?.ca?.subject || '—'}</b>
        </div>
        <div style={infoRow}>
          <span style={infoLabel}>Valid until</span>
          <b>{data?.ca?.notAfter ? dateTime(data.ca.notAfter) : '—'}</b>
        </div>
        <div style={{ ...infoRow, borderBottom: 'none' }}>
          <span style={infoLabel}>Issued client certificates</span>
          <b>{data?.issued?.length ?? 0}</b>
        </div>
      </div>

      <form className="form" onSubmit={issue}>
        <Field
          label="Client common name"
          value={cn}
          onChange={setCn}
          placeholder="ATAK-RAVEN01"
          required
        />
        <div className="form-actions">
          <button className="btn" type="submit" disabled={busy || !cn.trim()}>
            {busy ? 'Issuing…' : 'Generate client certificate'}
          </button>
          {feedback && (
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {feedback.msg}
            </span>
          )}
        </div>
      </form>

      {!compact && (
        <div style={{ marginTop: 16 }}>
          {selected.size > 0 && (
            <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', marginBottom: 8 }}>
              <span className="page-head__sub">{selected.size} selected</span>
              <button type="button" className="btn btn--sm" onClick={bulkRevoke}>Revoke selected</button>
              <button type="button" className="btn btn--ghost btn--sm" onClick={bulkRestore}>Restore selected</button>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setSelected(new Set())}>Clear</button>
            </div>
          )}
          <DataTable columns={[selectColumn, ...COLUMNS, revokeColumn]} rows={data?.issued ?? null} empty="No certificates issued yet." />
        </div>
      )}
    </Panel>
  );
}
