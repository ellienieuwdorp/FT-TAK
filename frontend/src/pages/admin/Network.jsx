// Network: the app-level port firewall. Each TAK-facing listener can be
// switched off (new connections refused immediately) and restricted to an
// IP/CIDR allowlist; a global whitelist applies to all four on top. The web
// console's own HTTP port is never gated, so you cannot lock yourself out.
//   GET /api/network
//   PUT /api/network   { globalAllowList, cotTcp:{enabled,allowList}, cotTls, marti, enrollment }

import { useEffect, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getNetwork, updateNetwork, getPublicCert, uploadPublicCert, clearPublicCert,
  configureAcme, renewAcme, setCertWebAccess, setNetworkPorts,
} from '../../api.js';
import { dateTime } from '../../format.js';

const splitList = (text) => text.split(/[\s,]+/).map((e) => e.trim()).filter(Boolean);
const joinList = (list) => (list ?? []).join(', ');

// Editable service-port fields. The HTTPS web port is the optional EXTRA
// listener toggled in the certificate panel; the port itself lives here.
const SVC_FIELDS = [
  ['httpPort', 'Web (HTTP)', '8088'],
  ['webHttpsPort', 'Web (HTTPS, extra listener)', '443'],
  ['enrollPort', 'Cert enrollment', '8446'],
  ['secureApiPort', 'Secure Marti API', '8443'],
  ['tlsPort', 'CoT TLS', '8089'],
  ['tcpPort', 'CoT TCP', '8087'],
];

const portStrings = (sp) =>
  Object.fromEntries(SVC_FIELDS.map(([key]) => [key, String(sp?.[key] ?? '')]));

const CERT_SOURCE_OPTIONS = [
  { value: 'public', label: 'Public (Let’s Encrypt / uploaded)' },
  { value: 'selfsigned', label: 'Self-signed (FT-TAK CA)' },
];

export default function Network() {
  const confirm = useConfirm();
  const [global, setGlobal] = useState('');
  const [ports, setPorts] = useState(null); // [{key,label,port,boundAtBoot,enabled,allowText}]
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [svcPorts, setSvcPorts] = useState(null); // string values while editing
  const [svcBusy, setSvcBusy] = useState(false);
  const [svcFeedback, setSvcFeedback] = useState(null);
  const [certSources, setCertSources] = useState(null); // { enrollment, web }
  const [cert, setCert] = useState(null);
  const [certBusy, setCertBusy] = useState(false);
  const [certFeedback, setCertFeedback] = useState(null);
  const [certMode, setCertMode] = useState(null); // selector; null = follow server
  const [acmeForm, setAcmeForm] = useState({ domain: '', email: '', tos: false });
  const certRef = useRef(null);
  const keyRef = useRef(null);

  const loadCert = async () => {
    const c = await getPublicCert();
    if (!c) return;
    setCert(c);
    setAcmeForm((f) => ({
      domain: f.domain || c.acme?.domain || '',
      email: f.email || c.acme?.email || '',
      tos: f.tos || Boolean(c.acme?.termsAccepted),
    }));
  };

  const enableAcme = async () => {
    setCertBusy(true);
    setCertFeedback(null);
    const res = await configureAcme({
      domain: acmeForm.domain.trim(),
      email: acmeForm.email.trim(),
      termsAccepted: acmeForm.tos,
    });
    setCertBusy(false);
    if (res.ok) {
      setCert(res.body);
      setCertFeedback({ ok: true, msg: 'Let’s Encrypt enabled — issuing in the background. Refresh for status; a restart serves the new certificate.' });
    } else {
      setCertFeedback({ ok: false, msg: res.body?.error || 'Could not enable Let’s Encrypt.' });
    }
  };

  const issueNow = async () => {
    const res = await renewAcme();
    if (res.ok) {
      setCert(res.body);
      setCertFeedback({ ok: true, msg: 'Issuance triggered — refresh in a minute for the result.' });
    }
  };

  const toggleWebAccess = async () => {
    const res = await setCertWebAccess(!cert?.webAccess);
    if (res.ok) {
      setCert(res.body);
      setCertFeedback({ ok: true, msg: 'Saved — a restart (re)binds the HTTPS web port.' });
    }
  };

  const applyCert = async () => {
    const certFile = certRef.current?.files?.[0];
    const keyFile = keyRef.current?.files?.[0];
    if (!certFile || !keyFile) {
      setCertFeedback({ ok: false, msg: 'Choose both fullchain.pem and privkey.pem.' });
      return;
    }
    setCertBusy(true);
    setCertFeedback(null);
    const res = await uploadPublicCert(certFile, keyFile);
    setCertBusy(false);
    if (res.ok) {
      setCert(res.body);
      setCertFeedback({ ok: true, msg: 'Saved — restart the server to start serving it on enrollment.' });
      if (certRef.current) certRef.current.value = '';
      if (keyRef.current) keyRef.current.value = '';
    } else {
      setCertFeedback({ ok: false, msg: res.body?.error || `Upload failed (HTTP ${res.status || '—'}).` });
    }
  };

  const removeCert = async () => {
    if (!(await confirm('Remove the public certificate? Enrollment returns to the self-signed CA cert after a restart.'))) return;
    const res = await clearPublicCert();
    if (res.ok) {
      setCert(res.body);
      setCertFeedback({ ok: true, msg: 'Cleared — restart the server to apply.' });
    }
  };

  const load = async () => {
    const n = await getNetwork();
    if (!n) return;
    setGlobal(joinList(n.globalAllowList));
    setPorts(n.ports.map((p) => ({ ...p, allowText: joinList(p.allowList) })));
    if (n.servicePorts) setSvcPorts(portStrings(n.servicePorts));
    if (n.certSources) setCertSources(n.certSources);
  };

  useEffect(() => {
    load();
    loadCert();
  }, []);

  const patchPort = (key, patch) =>
    setPorts((prev) => prev.map((p) => (p.key === key ? { ...p, ...patch } : p)));

  const patchSvc = (key, value) => setSvcPorts((prev) => ({ ...prev, [key]: value }));

  const saveSvcPorts = async () => {
    if (!svcPorts) return;
    const body = {};
    for (const [key, label] of SVC_FIELDS) {
      const v = Number(svcPorts[key]);
      if (!Number.isInteger(v) || v < 1 || v > 65535) {
        setSvcFeedback({ ok: false, msg: `${label}: ports must be whole numbers between 1 and 65535.` });
        return;
      }
      body[key] = v;
    }
    setSvcBusy(true);
    setSvcFeedback(null);
    const res = await setNetworkPorts(body);
    setSvcBusy(false);
    if (res.ok) {
      if (res.body?.servicePorts) setSvcPorts(portStrings(res.body.servicePorts));
      setSvcFeedback({ ok: true, msg: 'Saved — restart to apply.' });
    } else {
      setSvcFeedback({ ok: false, msg: res.body?.error || `Save failed (HTTP ${res.status || '—'}).` });
    }
  };

  const changeCertSource = async (field, value) => {
    const res = await setNetworkPorts({ [field]: value });
    if (res.ok) {
      if (res.body?.certSources) setCertSources(res.body.certSources);
      setCertFeedback({ ok: true, msg: 'Saved — restart to apply.' });
    } else {
      setCertFeedback({ ok: false, msg: res.body?.error || 'Save failed.' });
    }
  };

  const save = async () => {
    if (!ports) return;
    setBusy(true);
    setFeedback(null);
    const body = { globalAllowList: splitList(global) };
    for (const p of ports) {
      body[p.key] = { enabled: p.enabled, allowList: splitList(p.allowText) };
    }
    const res = await updateNetwork(body);
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'Saved — applies to new connections immediately.' });
      setGlobal(joinList(res.body.globalAllowList));
      setPorts(res.body.ports.map((p) => ({ ...p, allowText: joinList(p.allowList) })));
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Save failed (HTTP ${res.status || '—'}).` });
    }
  };

  const columns = [
    {
      key: 'label',
      header: 'Listener',
      render: (p) => (
        <span>
          {p.label}
          {p.proxied && (
            <span className="chip chip--off" style={{ marginLeft: 8 }} title="Matched on the X-Forwarded-For client IP (behind nginx). Scoped to /api + /hub — device enrollment is never affected.">
              proxied · XFF
            </span>
          )}
        </span>
      ),
    },
    { key: 'port', header: 'Port', render: (p) => <span className="data-table__mono">:{p.port}</span> },
    {
      key: 'status',
      header: 'Status',
      render: (p) => (
        <span className={`chip ${p.enabled && p.boundAtBoot ? 'chip--brand' : 'chip--off'}`}>
          {!p.boundAtBoot ? 'not bound' : p.enabled ? 'enabled' : 'disabled'}
        </span>
      ),
    },
    {
      key: 'allow',
      header: 'IP allowlist (empty = any)',
      render: (p) => (
        <input
          className="field__input"
          style={{ minWidth: 260 }}
          value={p.allowText}
          placeholder="e.g. 192.168.1.0/24, 10.0.0.5"
          onChange={(e) => patchPort(p.key, { allowText: e.target.value })}
          aria-label={`${p.label} allowlist`}
        />
      ),
    },
    {
      key: 'actions',
      header: '',
      render: (p) =>
        p.canDisable === false ? (
          <span className="chip chip--brand" title="The web console can only be IP-restricted, never switched off">
            always on
          </span>
        ) : (
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() => patchPort(p.key, { enabled: !p.enabled })}
          >
            {p.enabled ? 'Disable' : 'Enable'}
          </button>
        ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Network</h1>
        <div className="page-head__sub">Port firewall &amp; IP allowlists</div>
      </div>

      <Panel title="Global IP Whitelist">
        <p className="panel__note">
          When set, every <b>TAK</b> port below only accepts these sources (single IPs or CIDR blocks,
          separated by commas). Per-port lists restrict further on top. This global list does
          <b> not</b> apply to the Web console row — that has its own allowlist, with a lock-out guard
          and a CLI bypass (see TAK Ports below).
        </p>
        <form className="form" onSubmit={(e) => e.preventDefault()}>
          <Field
            label="Allowed IPs / CIDRs (empty = any)"
            value={global}
            onChange={setGlobal}
            placeholder="e.g. 192.168.1.0/24, 203.0.113.7"
            wide
          />
        </form>
      </Panel>

      <Panel title="Service Ports">
        <p className="panel__note">
          Listening port for each service. Changes apply on the next restart — make sure any
          container port mappings and firewall rules match before restarting, or the service
          becomes unreachable. Web (HTTPS) is an optional extra listener toggled in the
          certificate panel below; the primary web port stays Web (HTTP).
        </p>
        <form className="form" onSubmit={(e) => { e.preventDefault(); saveSvcPorts(); }}>
          {SVC_FIELDS.map(([key, label, placeholder]) => (
            <Field
              key={key}
              label={label}
              type="number"
              min={1}
              max={65535}
              value={svcPorts?.[key] ?? ''}
              onChange={(v) => patchSvc(key, v)}
              placeholder={placeholder}
            />
          ))}
          <div className="form-actions" style={{ marginTop: 12 }}>
            <button className="btn" type="submit" disabled={svcBusy || !svcPorts}>
              {svcBusy ? 'Saving…' : 'Save ports'}
            </button>
            {svcFeedback && (
              <span className={`form-feedback ${svcFeedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {svcFeedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="HTTPS Certificate · enrollment & web access">
        <p className="panel__note">
          The certificate served on the certificate-enrollment endpoint and (optionally) a direct
          HTTPS web port. The Marti API and CoT stream always keep the self-signed FT-TAK CA cert
          that enrolled devices trust. Three modes: the built-in self-signed cert, an
          auto-managed Let&apos;s Encrypt certificate (the server issues and renews it itself —
          port 80 must reach this server for validation), or a custom uploaded pair.
        </p>
        {cert && (
          <p className="panel__note">
            Serving now:{' '}
            {cert.activeSinceBoot ? (
              <>
                <span className="chip chip--brand">public certificate</span>{' '}
                <span className="data-table__mono">{cert.activeSubject}</span> · expires {dateTime(cert.activeNotAfter)}
              </>
            ) : (
              <span className="chip chip--off">self-signed FT-TAK CA</span>
            )}
            {' · mode: '}<span className="data-table__mono">{cert.mode}</span>
            {cert.configured && !cert.activeSinceBoot && ' — configured; restart the server to serve it.'}
            {cert.pendingRestart && ' (restart pending)'}
            {cert.configured && !cert.filesValid && ' · configured files are missing or unreadable!'}
          </p>
        )}

        <div className="form-actions" style={{ flexWrap: 'wrap', marginBottom: 10 }}>
          {['selfsigned', 'acme', 'custom'].map((m) => (
            <button
              key={m}
              type="button"
              className={`btn btn--sm ${(certMode ?? cert?.mode) === m ? '' : 'btn--ghost'}`}
              onClick={() => setCertMode(m)}
            >
              {m === 'selfsigned' ? 'Self-signed' : m === 'acme' ? "Let's Encrypt (auto)" : 'Custom certificate'}
            </button>
          ))}
        </div>

        {(certMode ?? cert?.mode) === 'selfsigned' && (
          <div className="form-actions" style={{ flexWrap: 'wrap' }}>
            <span className="panel__note" style={{ margin: 0 }}>
              Enrollment serves the FT-TAK CA certificate (devices import the truststore).
            </span>
            {cert?.mode !== 'selfsigned' && (
              <button className="btn" type="button" onClick={removeCert}>Switch to self-signed</button>
            )}
          </div>
        )}

        {(certMode ?? cert?.mode) === 'acme' && (
          <form className="form" onSubmit={(e) => { e.preventDefault(); enableAcme(); }}>
            <Field label="Public DNS name" value={acmeForm.domain} onChange={(v) => setAcmeForm({ ...acmeForm, domain: v })} placeholder="tak.example.com" required />
            <Field label="Contact email" value={acmeForm.email} onChange={(v) => setAcmeForm({ ...acmeForm, email: v })} placeholder="ops@example.com" required />
            <label className="field" style={{ flexDirection: 'row', alignItems: 'center', gap: 8 }}>
              <input type="checkbox" checked={acmeForm.tos} onChange={(e) => setAcmeForm({ ...acmeForm, tos: e.target.checked })} />
              <span className="field__label" style={{ margin: 0 }}>
                Accept the Let&apos;s Encrypt Terms of Service
              </span>
            </label>
            <div className="form-actions" style={{ flexWrap: 'wrap' }}>
              <button className="btn" type="submit" disabled={certBusy || !acmeForm.domain.trim() || !acmeForm.email.trim() || !acmeForm.tos}>
                {certBusy ? 'Saving…' : cert?.mode === 'acme' ? 'Save & re-issue' : 'Enable Let’s Encrypt'}
              </button>
              {cert?.mode === 'acme' && (
                <button className="btn btn--ghost" type="button" onClick={issueNow}>Issue / renew now</button>
              )}
            </div>
            {cert?.mode === 'acme' && cert.acme && (
              <p className="panel__note">
                {cert.acme.inProgress ? 'Issuance in progress… ' : ''}
                {cert.acme.certNotAfter && <>Current ACME cert expires {dateTime(cert.acme.certNotAfter)} (auto-renews &lt;30 days). </>}
                {cert.acme.lastRunAt && <>Last attempt {dateTime(cert.acme.lastRunAt)}. </>}
                {cert.acme.lastError && <span className="form-feedback form-feedback--error">Last error: {cert.acme.lastError}</span>}
              </p>
            )}
          </form>
        )}

        {(certMode ?? cert?.mode) === 'custom' && (
          <div className="form-actions" style={{ flexWrap: 'wrap' }}>
            <label className="field" style={{ maxWidth: 280 }}>
              <span className="field__label">Certificate chain (fullchain.pem)</span>
              <input ref={certRef} className="field__input" type="file" accept=".pem,.crt,.cer" />
            </label>
            <label className="field" style={{ maxWidth: 280 }}>
              <span className="field__label">Private key (privkey.pem)</span>
              <input ref={keyRef} className="field__input" type="file" accept=".pem,.key" />
            </label>
            <button className="btn" type="button" onClick={applyCert} disabled={certBusy}>
              {certBusy ? 'Uploading…' : 'Apply Certificate'}
            </button>
          </div>
        )}

        <div className="form-actions" style={{ flexWrap: 'wrap', marginTop: 12 }}>
          <label className="field" style={{ flexDirection: 'row', alignItems: 'center', gap: 8 }}>
            <input type="checkbox" checked={Boolean(cert?.webAccess)} onChange={toggleWebAccess} />
            <span className="field__label" style={{ margin: 0 }}>
              Serve the web UI on an EXTRA HTTPS port with this certificate
            </span>
          </label>
          <span className="panel__note" style={{ margin: 0, flexBasis: '100%' }}>
            Adds a second listener on the Web (HTTPS) port set in Service Ports above
            (currently :{svcPorts?.webHttpsPort || cert?.webHttpsPort || 443}). The primary
            web port (:{svcPorts?.httpPort || 8088}, usually behind a reverse proxy) is
            unaffected, and the extra listener is skipped automatically when a proxy
            already owns the port.
          </span>
          {certFeedback && (
            <span className={`form-feedback ${certFeedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {certFeedback.msg}
            </span>
          )}
        </div>

        {certSources && (
          <div className="form-actions" style={{ flexWrap: 'wrap', marginTop: 12, alignItems: 'flex-end' }}>
            <SelectField
              label="Enrollment listener certificate"
              value={certSources.enrollment || 'public'}
              onChange={(v) => changeCertSource('enrollmentCertSource', v)}
              options={CERT_SOURCE_OPTIONS}
            />
            <SelectField
              label="HTTPS web listener certificate"
              value={certSources.web || 'public'}
              onChange={(v) => changeCertSource('webCertSource', v)}
              options={CERT_SOURCE_OPTIONS}
            />
            <span className="panel__note" style={{ margin: 0 }}>
              Per-listener choice; &ldquo;public&rdquo; falls back to the CA cert until a public
              certificate is loaded. The Marti API and CoT stream always keep the FT-TAK CA.
              Applies on restart.
            </span>
          </div>
        )}
      </Panel>

      <Panel title="TAK Ports">
        <p className="panel__note">
          Disabling a port refuses new connections instantly; established streams stay up until the
          client reconnects. &ldquo;Not bound&rdquo; means the listener is switched off in the server
          configuration and the rules below will apply once it is bound again.
        </p>
        <p className="panel__note">
          The <b>Web console</b> row is always on — you can only IP-restrict it, not disable it. It&apos;s
          an app-level firewall for servers with no OS firewall: it matches the real client IP
          (<code>X-Forwarded-For</code> behind nginx, the socket otherwise) and <b>denies the browser
          console</b> (authenticated <code>/api</code> + <code>/hub</code>) from any IP not on its list.
          It does <b>not</b> break the rest of the stack — TAK enrollment, device-facing endpoints
          (truststore, ATAK descriptors/tiles, basemaps, data packages, the gateway installer, video
          hooks) and <b>API-key machine clients</b> (field gateways, integrations) stay reachable from
          any IP, since they self-authenticate. The global whitelist above does <b>not</b> touch this
          row. If a bad list locks you out, set <code>FtTak__Network__WebFirewallBypass=true</code> on
          the api container and restart to regain access.
        </p>
        <DataTable columns={columns} rows={ports} rowKey={(p) => p.key} empty="Loading…" />
        <div className="form-actions" style={{ marginTop: 12 }}>
          <button className="btn" type="button" onClick={save} disabled={busy || !ports}>
            {busy ? 'Saving…' : 'Save changes'}
          </button>
          {feedback && (
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {feedback.msg}
            </span>
          )}
        </div>
      </Panel>
    </>
  );
}
