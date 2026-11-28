// First-run setup wizard. Shown full-screen while the server is unconfigured
// (no administrator account yet). Walks the operator through the CA, the first
// administrator, and hands off to the console. Server config + cert management
// deepen here as those features land.

import { useEffect, useRef, useState } from 'react';
import {
  createSetupAdmin, createSetupCa, getCerts, getNetwork, getPublicCert, login,
  setCertWebAccess, setNetworkPorts, setupPublicCert,
} from '../api.js';
import { Field, SelectField } from '../components/Field.jsx';

const STEPS = ['Welcome', 'Certificate Authority', 'HTTPS & Web', 'Administrator', 'Network & Certs', 'Done'];

// Service ports offered in the Network & Certs step (key, label, default).
const NET_PORTS = [
  ['httpPort', 'Web (HTTP) — primary web port', '8088'],
  ['webHttpsPort', 'Web (HTTPS, extra listener)', '443'],
  ['enrollPort', 'Cert enrollment', '8446'],
  ['secureApiPort', 'Secure Marti API', '8443'],
  ['tlsPort', 'CoT TLS', '8089'],
  ['tcpPort', 'CoT TCP', '8087'],
];

const CERT_SOURCE_OPTIONS = [
  { value: 'public', label: 'Public (Let’s Encrypt / uploaded)' },
  { value: 'selfsigned', label: 'Self-signed (FT-TAK CA)' },
];

const shell = {
  minHeight: '100vh',
  background: 'var(--surface-page)',
  color: 'var(--ink-primary)',
  display: 'flex',
  alignItems: 'center',
  justifyContent: 'center',
  fontFamily: 'var(--font-body), sans-serif',
};
const card = {
  width: 'min(560px, 92vw)',
  background: 'var(--surface-panel)',
  border: '1px solid var(--border-panel)',
  borderRadius: 4,
  padding: '28px 32px 32px',
};
const label = { fontFamily: 'var(--font-label), sans-serif', textTransform: 'uppercase', letterSpacing: '1.5px', fontSize: 12, color: 'var(--ink-muted)' };

export default function SetupWizard({ onComplete }) {
  const [step, setStep] = useState(0);
  const [ca, setCa] = useState(null);
  const [caForm, setCaForm] = useState({
    commonName: 'FT-TAK CA',
    organization: 'Frost Technologies',
    organizationalUnit: '',
    locality: '',
    state: '',
    country: '',
    hostname: '',
  });
  const [admin, setAdmin] = useState({ username: '', displayName: '', password: '' });
  const [pub, setPub] = useState({ mode: 'selfsigned', domain: '', email: '', tos: false, webAccess: true });
  const [net, setNet] = useState({
    httpPort: '8088', webHttpsPort: '443', enrollPort: '8446', secureApiPort: '8443',
    tlsPort: '8089', tcpPort: '8087', enrollmentCertSource: 'public', webCertSource: 'public',
    webAccess: true,
  });
  const initialWebAccess = useRef(null); // server value; only PUT the toggle when changed
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState(null);

  useEffect(() => {
    getCerts().then((d) => d && setCa(d.ca));
  }, []);

  const saveCa = async () => {
    setBusy(true);
    setErr(null);
    const res = await createSetupCa(caForm);
    setBusy(false);
    if (res.ok) {
      if (res.body?.subject) setCa({ subject: res.body.subject, notAfter: res.body.notAfter });
      setStep(2);
    } else {
      setErr(res.body?.error || `Failed (HTTP ${res.status || '—'}).`);
    }
  };

  const savePublicCert = async () => {
    setBusy(true);
    setErr(null);
    const res = await setupPublicCert({
      mode: pub.mode,
      acmeDomain: pub.domain.trim() || undefined,
      acmeEmail: pub.email.trim() || undefined,
      acmeTermsAccepted: pub.tos,
      webAccess: pub.webAccess,
    });
    setBusy(false);
    if (res.ok) setStep(3);
    else setErr(res.body?.error || `Failed (HTTP ${res.status || '—'}).`);
  };

  const createAdmin = async () => {
    setBusy(true);
    setErr(null);
    const res = await createSetupAdmin(admin);
    if (!res.ok) {
      setBusy(false);
      setErr(res.body?.error || `Failed (HTTP ${res.status || '—'}).`);
      return;
    }
    // Sign in as the new admin so the network step's admin-gated saves work,
    // and prefill it with the server's current values.
    const auth = await login(admin.username.trim(), admin.password);
    if (auth.ok) {
      const [n, c] = await Promise.all([getNetwork(), getPublicCert()]);
      setNet((prev) => {
        const next = { ...prev };
        if (n?.servicePorts) {
          for (const [key] of NET_PORTS) {
            if (n.servicePorts[key] != null) next[key] = String(n.servicePorts[key]);
          }
        }
        if (n?.certSources) {
          next.enrollmentCertSource = n.certSources.enrollment || 'public';
          next.webCertSource = n.certSources.web || 'public';
        }
        if (c) next.webAccess = Boolean(c.webAccess);
        return next;
      });
      if (c) initialWebAccess.current = Boolean(c.webAccess);
      setBusy(false);
      setStep(4);
    } else {
      // No token — the admin-gated saves can't work; defaults stay in place.
      setBusy(false);
      setStep(5);
    }
  };

  const saveNetwork = async () => {
    const body = {};
    for (const [key, labelText] of NET_PORTS) {
      const raw = String(net[key] ?? '').trim();
      if (!raw) continue; // optional — empty keeps the current value
      const v = Number(raw);
      if (!Number.isInteger(v) || v < 1 || v > 65535) {
        setErr(`${labelText}: ports must be whole numbers between 1 and 65535.`);
        return;
      }
      body[key] = v;
    }
    body.enrollmentCertSource = net.enrollmentCertSource;
    body.webCertSource = net.webCertSource;
    setBusy(true);
    setErr(null);
    const res = await setNetworkPorts(body);
    if (res.ok && initialWebAccess.current !== null && net.webAccess !== initialWebAccess.current) {
      await setCertWebAccess(net.webAccess);
    }
    setBusy(false);
    if (res.ok) setStep(5);
    else setErr(res.body?.error || `Failed (HTTP ${res.status || '—'}).`);
  };

  return (
    <div style={shell}>
      <div style={card}>
        <div style={{ display: 'flex', alignItems: 'center', gap: 14, marginBottom: 6 }}>
          <img src="/frost-logo.png" alt="Frost" style={{ height: 36 }} />
          <div style={{ fontFamily: 'var(--font-label), sans-serif', fontWeight: 700, letterSpacing: '1.5px', fontSize: 20 }}>
            FT-TAK <span className="accent">//</span> SETUP
          </div>
        </div>

        {/* stepper */}
        <div style={{ display: 'flex', gap: 8, margin: '18px 0 22px' }}>
          {STEPS.map((s, i) => (
            <div key={s} style={{ flex: 1 }}>
              <div style={{ height: 3, background: i <= step ? 'var(--brand)' : 'var(--border-panel)' }} />
              <div style={{ ...label, marginTop: 6, color: i === step ? 'var(--ink-secondary)' : 'var(--ink-muted)' }}>{s}</div>
            </div>
          ))}
        </div>

        {step === 0 && (
          <div>
            <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 10px' }}>Welcome to FT-TAK</h2>
            <p style={{ color: 'var(--ink-secondary)', lineHeight: 1.6 }}>
              Frost Team Awareness Kit server. A few steps to get the server ready: confirm the
              certificate authority, create your administrator account, and you're in.
            </p>
            <div style={{ marginTop: 22 }}>
              <button className="btn" onClick={() => setStep(1)}>Begin setup</button>
            </div>
          </div>
        )}

        {step === 1 && (
          <div>
            <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 10px' }}>Certificate Authority</h2>
            <p style={{ color: 'var(--ink-secondary)', lineHeight: 1.6, marginBottom: 14 }}>
              These details brand the CA that signs the server and TAK client certificates. Leave the
              defaults if unsure — you can issue client certs from the Certificates page later.
            </p>
            <form className="form" onSubmit={(e) => { e.preventDefault(); saveCa(); }}>
              <Field label="CA name (CN)" value={caForm.commonName} onChange={(v) => setCaForm({ ...caForm, commonName: v })} placeholder="FT-TAK CA" required />
              <Field label="Organisation (O)" value={caForm.organization} onChange={(v) => setCaForm({ ...caForm, organization: v })} placeholder="Frost Technologies" />
              <Field label="Org. unit (OU)" value={caForm.organizationalUnit} onChange={(v) => setCaForm({ ...caForm, organizationalUnit: v })} placeholder="Operations" />
              <Field label="Locality (L)" value={caForm.locality} onChange={(v) => setCaForm({ ...caForm, locality: v })} placeholder="City" />
              <Field label="State / province (ST)" value={caForm.state} onChange={(v) => setCaForm({ ...caForm, state: v })} placeholder="State" />
              <Field label="Country (C)" value={caForm.country} onChange={(v) => setCaForm({ ...caForm, country: v })} placeholder="NL" />
              <Field label="Server hostname (SAN)" value={caForm.hostname} onChange={(v) => setCaForm({ ...caForm, hostname: v })} placeholder="tak.example.com" />
              <div className="form-actions" style={{ marginTop: 8 }}>
                <button type="button" className="btn btn--ghost" onClick={() => setStep(0)}>Back</button>
                <button type="submit" className="btn" disabled={busy || !caForm.commonName.trim()}>
                  {busy ? 'Generating…' : 'Generate CA & continue'}
                </button>
                {err && <span className="form-feedback form-feedback--error">{err}</span>}
              </div>
            </form>
          </div>
        )}

        {step === 2 && (
          <div>
            <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 10px' }}>HTTPS &amp; web access</h2>
            <p style={{ color: 'var(--ink-secondary)', lineHeight: 1.6, marginBottom: 14 }}>
              How should the certificate-enrollment endpoint (and optionally the web UI) present
              itself? The TAK data ports always use the CA above; this only affects HTTPS.
            </p>
            <div style={{ display: 'flex', gap: 8, marginBottom: 14, flexWrap: 'wrap' }}>
              {[['selfsigned', 'Self-signed'], ['acme', "Let's Encrypt (auto)"], ['custom', 'Custom cert (upload later)']].map(([m, labelText]) => (
                <button
                  key={m}
                  type="button"
                  className={`btn btn--sm ${pub.mode === m ? '' : 'btn--ghost'}`}
                  onClick={() => setPub({ ...pub, mode: m })}
                >
                  {labelText}
                </button>
              ))}
            </div>
            {pub.mode === 'acme' && (
              <div className="form">
                <Field label="Public DNS name" value={pub.domain} onChange={(v) => setPub({ ...pub, domain: v })} placeholder="tak.example.com" required />
                <Field label="Contact email" value={pub.email} onChange={(v) => setPub({ ...pub, email: v })} placeholder="ops@example.com" required />
                <label style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                  <input type="checkbox" checked={pub.tos} onChange={(e) => setPub({ ...pub, tos: e.target.checked })} />
                  <span style={label}>Accept the Let&apos;s Encrypt Terms of Service</span>
                </label>
                <p style={{ color: 'var(--ink-muted)', fontSize: 12, lineHeight: 1.5 }}>
                  Validation needs port 80 of {pub.domain || 'the domain'} to reach this server.
                  The certificate is issued in the background and renews itself.
                </p>
              </div>
            )}
            {pub.mode === 'custom' && (
              <p style={{ color: 'var(--ink-muted)', fontSize: 12, lineHeight: 1.5 }}>
                Upload the certificate pair after setup under Admin → Network.
              </p>
            )}
            <label style={{ display: 'flex', alignItems: 'center', gap: 8, marginTop: 10 }}>
              <input type="checkbox" checked={pub.webAccess} onChange={(e) => setPub({ ...pub, webAccess: e.target.checked })} />
              <span style={label}>Serve the web UI over HTTPS on :443 with the same certificate</span>
            </label>
            <div className="form-actions" style={{ marginTop: 16 }}>
              <button type="button" className="btn btn--ghost" onClick={() => setStep(1)}>Back</button>
              <button
                type="button"
                className="btn"
                disabled={busy || (pub.mode === 'acme' && (!pub.domain.trim() || !pub.email.trim() || !pub.tos))}
                onClick={savePublicCert}
              >
                {busy ? 'Saving…' : 'Save & continue'}
              </button>
              {err && <span className="form-feedback form-feedback--error">{err}</span>}
            </div>
          </div>
        )}

        {step === 3 && (
          <div>
            <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 10px' }}>Create administrator</h2>
            <p style={{ color: 'var(--ink-secondary)', lineHeight: 1.6, marginBottom: 14 }}>
              This account gets the <b>administrator</b> role and unlocks the admin console.
            </p>
            <form className="form" onSubmit={(e) => { e.preventDefault(); createAdmin(); }}>
              <Field label="Username" value={admin.username} onChange={(v) => setAdmin({ ...admin, username: v })} placeholder="admin" required />
              <Field label="Display name" value={admin.displayName} onChange={(v) => setAdmin({ ...admin, displayName: v })} placeholder="Full name" />
              <Field label="Password" type="password" value={admin.password} onChange={(v) => setAdmin({ ...admin, password: v })} placeholder="••••••••" required />
              <div className="form-actions" style={{ marginTop: 8 }}>
                <button type="button" className="btn btn--ghost" onClick={() => setStep(2)}>Back</button>
                <button type="submit" className="btn" disabled={busy || !admin.username.trim() || !admin.password.trim()}>
                  {busy ? 'Creating…' : 'Create administrator'}
                </button>
                {err && <span className="form-feedback form-feedback--error">{err}</span>}
              </div>
            </form>
          </div>
        )}

        {step === 4 && (
          <div>
            <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 10px' }}>Network &amp; certificates</h2>
            <p style={{ color: 'var(--ink-secondary)', lineHeight: 1.6, marginBottom: 14 }}>
              Listening ports and per-listener certificates, prefilled with the current values.
              Everything here is optional — Skip keeps the defaults; changes apply when the
              server (re)starts. The HTTPS web port is an <b>extra</b> listener: the primary
              web port stays Web (HTTP), usually behind a reverse proxy.
            </p>
            <form className="form" onSubmit={(e) => { e.preventDefault(); saveNetwork(); }}>
              {NET_PORTS.map(([key, labelText, placeholder]) => (
                <Field
                  key={key}
                  label={labelText}
                  type="number"
                  min={1}
                  max={65535}
                  value={net[key]}
                  onChange={(v) => setNet({ ...net, [key]: v })}
                  placeholder={placeholder}
                />
              ))}
              <label style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                <input
                  type="checkbox"
                  checked={net.webAccess}
                  onChange={(e) => setNet({ ...net, webAccess: e.target.checked })}
                />
                <span style={label}>Serve the web UI on the extra HTTPS port above</span>
              </label>
              <SelectField
                label="Enrollment listener certificate"
                value={net.enrollmentCertSource}
                onChange={(v) => setNet({ ...net, enrollmentCertSource: v })}
                options={CERT_SOURCE_OPTIONS}
              />
              <SelectField
                label="HTTPS web listener certificate"
                value={net.webCertSource}
                onChange={(v) => setNet({ ...net, webCertSource: v })}
                options={CERT_SOURCE_OPTIONS}
              />
              <p style={{ color: 'var(--ink-muted)', fontSize: 12, lineHeight: 1.5 }}>
                &ldquo;Public&rdquo; falls back to the FT-TAK CA cert until a public certificate
                is loaded. The Marti API and CoT stream always keep the FT-TAK CA.
              </p>
              <div className="form-actions" style={{ marginTop: 8 }}>
                <button type="button" className="btn btn--ghost" onClick={() => setStep(5)}>Skip</button>
                <button type="submit" className="btn" disabled={busy}>
                  {busy ? 'Saving…' : 'Save & continue'}
                </button>
                {err && <span className="form-feedback form-feedback--error">{err}</span>}
              </div>
            </form>
          </div>
        )}

        {step === 5 && (
          <div>
            <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 10px' }}>Setup complete</h2>
            <p style={{ color: 'var(--ink-secondary)', lineHeight: 1.6 }}>
              FT-TAK is configured. You can manage users, certificates, missions, federations and more
              from the admin console.
            </p>
            <div style={{ marginTop: 22 }}>
              <button className="btn" onClick={onComplete}>Enter FT-TAK</button>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
