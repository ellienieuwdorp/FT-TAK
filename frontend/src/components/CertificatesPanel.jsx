// Certificate authority panel: CA status, a "generate client certificate" form
// (downloads the .p12 straight away), and the issued-cert ledger. Reused on the
// dashboard (compact) and the Certificates page (full table).

import { useEffect, useState } from 'react';
import Panel from './Panel.jsx';
import DataTable from './DataTable.jsx';
import { Field } from './Field.jsx';
import { getCerts, issueCert, revokeCert, unrevokeCert } from '../api.js';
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
          <DataTable columns={[...COLUMNS, revokeColumn]} rows={data?.issued ?? null} empty="No certificates issued yet." />
        </div>
      )}
    </Panel>
  );
}
