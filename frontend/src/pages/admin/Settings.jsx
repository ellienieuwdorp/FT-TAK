// Server settings. Currently the public base hostname that gets baked into
// anything generated server-side (TAK data packages' connectString, links).
//   GET /api/settings
//   PUT /api/settings { baseHostname }

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import { Field, CheckField, SelectField } from '../../components/Field.jsx';
import { getSettings, updateSettings, runRetentionSweep } from '../../api.js';

export default function Settings() {
  const [settings, setSettings] = useState(null);
  const [baseHostname, setBaseHostname] = useState('');
  const [certValidityDays, setCertValidityDays] = useState('730');
  const [retention, setRetention] = useState({ enabled: true, days: '7', keepLatest: true, sweepMinutes: '60', maxPoints: '0' });
  const [enrollCert, setEnrollCert] = useState({ type: 'selfsigned', certFile: '', keyFile: '' });
  const [feedback, setFeedback] = useState(null);
  const [sweepFeedback, setSweepFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const [sweeping, setSweeping] = useState(false);

  useEffect(() => {
    (async () => {
      const s = await getSettings();
      if (s) {
        setSettings(s);
        setBaseHostname(s.baseHostname || '');
        setCertValidityDays(String(s.certValidityDays ?? 730));
        setRetention({
          enabled: s.retentionEnabled ?? true,
          days: String(s.retentionCotMaxAgeDays ?? 7),
          keepLatest: s.retentionKeepLatestPerUid ?? true,
          sweepMinutes: String(s.retentionSweepMinutes ?? 60),
          maxPoints: String(s.retentionMaxPointsPerUid ?? 0),
        });
        setEnrollCert({
          type: s.enrollmentCertType || 'selfsigned',
          certFile: s.enrollmentCertFile || '',
          keyFile: s.enrollmentKeyFile || '',
        });
      }
    })();
  }, []);

  const save = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const days = Math.max(1, Math.min(7300, Number(certValidityDays) || 730));
    const res = await updateSettings({
      baseHostname,
      certValidityDays: days,
      retentionEnabled: retention.enabled,
      retentionCotMaxAgeDays: Math.max(1, Math.min(3650, Number(retention.days) || 7)),
      retentionKeepLatestPerUid: retention.keepLatest,
      retentionSweepMinutes: Math.max(5, Math.min(1440, Number(retention.sweepMinutes) || 60)),
      retentionMaxPointsPerUid: Math.max(0, Math.min(100000, Number(retention.maxPoints) || 0)),
      enrollmentCertType: enrollCert.type,
      enrollmentCertFile: enrollCert.certFile.trim(),
      enrollmentKeyFile: enrollCert.keyFile.trim(),
    });
    setBusy(false);
    if (res.ok) {
      setBaseHostname(res.body?.baseHostname ?? baseHostname);
      setCertValidityDays(String(res.body?.certValidityDays ?? days));
      setFeedback({ ok: true, msg: 'Settings saved.' });
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const validityYears = (Number(certValidityDays) / 365).toFixed(1);

  const effective = (baseHostname || window.location.hostname || 'localhost').trim();

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Settings</h1>
        <div className="page-head__sub">Server configuration</div>
      </div>

      <Panel title="Public Address">
        <form className="form" onSubmit={save}>
          <Field
            label="Base hostname"
            value={baseHostname}
            onChange={setBaseHostname}
            placeholder="tak.example.com or 192.168.50.29"
          />
          <p className="note">
            The host clients use to reach this server. It is baked into generated TAK data packages
            (the <code>connectString</code>) and other server-generated links. Leave blank to use
            whatever host the request arrived on. No scheme or port — just the host.
          </p>
          <p className="note">
            Generated connection string preview:{' '}
            <code>{effective}:{settings?.tlsPort ?? 8089}:ssl</code>
          </p>

          <Field
            label="Certificate validity (days)"
            type="number"
            value={certValidityDays}
            onChange={setCertValidityDays}
            placeholder="730"
          />
          <p className="note">
            Default lifetime of client certificates the CA issues (enrollment packages, CSR
            signing, manual issue). <b>{certValidityDays || 730}</b> days ≈ <b>{validityYears}</b> years.
            Applies to newly issued certs only. Range 1–7300.
          </p>

          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy}>
              {busy ? 'Saving…' : 'Save Settings'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="Enrollment HTTPS Certificate">
        <form className="form" onSubmit={save}>
          <p className="note">
            The certificate served on the enrollment port (<b>:{settings?.enrollPort ?? 8446}</b>) that
            devices hit to get their client cert. A publicly-trusted cert (Let&apos;s Encrypt) lets a
            phone enroll with no truststore import first. Every other TLS surface (Marti :{settings?.secureApiPort ?? 8443},
            CoT :{settings?.tlsPort ?? 8089}) always uses the FT-TAK CA cert, regardless of this.
          </p>
          <SelectField
            label="Certificate type"
            value={enrollCert.type}
            onChange={(v) => setEnrollCert({ ...enrollCert, type: v })}
            options={[
              { value: 'selfsigned', label: 'Self-signed (FT-TAK CA)' },
              { value: 'letsencrypt', label: "Let's Encrypt / custom PEM" },
            ]}
          />
          {enrollCert.type === 'letsencrypt' && (
            <>
              <Field
                label="Certificate PEM path (fullchain)"
                value={enrollCert.certFile}
                onChange={(v) => setEnrollCert({ ...enrollCert, certFile: v })}
                placeholder="/etc/letsencrypt/live/tak.example.com/fullchain.pem"
              />
              <Field
                label="Private key PEM path"
                value={enrollCert.keyFile}
                onChange={(v) => setEnrollCert({ ...enrollCert, keyFile: v })}
                placeholder="/etc/letsencrypt/live/tak.example.com/privkey.pem"
              />
              <p className="note">
                Paths are read on the server; the container must be able to read them (mount the
                certbot directory into the api container). Renewals are picked up on restart.
              </p>
            </>
          )}
          <p className="note">
            {settings?.enrollmentCertActive
              ? <>Active: <b>custom cert</b> — {settings.enrollmentCertSubject} · expires {settings.enrollmentCertExpires ? new Date(settings.enrollmentCertExpires).toLocaleDateString() : '—'}.</>
              : <>Active: <b>FT-TAK CA cert</b> (self-signed).</>}
            {' '}<b>Changing this requires a server restart</b> — Kestrel binds the cert at startup.
          </p>
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy}>
              {busy ? 'Saving…' : 'Save Settings'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="Data Retention">
        <form className="form" onSubmit={save}>
          <CheckField
            label="Automatic cleanup enabled"
            checked={retention.enabled}
            onChange={(v) => setRetention({ ...retention, enabled: v })}
          />
          <Field
            label="Keep CoT history (days)"
            type="number"
            value={retention.days}
            onChange={(v) => setRetention({ ...retention, days: v })}
            placeholder="7"
          />
          <CheckField
            label="Always keep each object's latest event"
            checked={retention.keepLatest}
            onChange={(v) => setRetention({ ...retention, keepLatest: v })}
          />
          <Field
            label="Sweep every (minutes)"
            type="number"
            value={retention.sweepMinutes}
            onChange={(v) => setRetention({ ...retention, sweepMinutes: v })}
            placeholder="60"
          />
          <Field
            label="Max points per track (0 = unlimited)"
            type="number"
            value={retention.maxPoints}
            onChange={(v) => setRetention({ ...retention, maxPoints: v })}
            placeholder="0"
          />
          <p className="note">
            Caps the stored history per object to its newest N events — e.g. <b>3</b> keeps only each
            track's last 3 points. Tames feeds that <em>do</em> persist. For AIS / ADS-B, the better
            lever is each plugin's <b>Persist to history</b> toggle: off = live-only (nothing stored).
          </p>
          <p className="note">
            The CoT journal is the server's history — positions, track trails, chat and markers all
            live in it, so this is what keeps the database bounded. "Keep latest" preserves each
            object's most recent event (static markers stay on the map) while trimming the trail
            behind it.
            {settings?.retentionLastSweepAt
              ? ` Last sweep ${new Date(settings.retentionLastSweepAt).toLocaleString()} removed ${settings.retentionLastSweepDeleted ?? 0} rows.`
              : ' No sweep has run yet since start-up.'}
          </p>
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy}>
              {busy ? 'Saving…' : 'Save Settings'}
            </button>
            <button
              className="btn"
              type="button"
              disabled={sweeping}
              onClick={async () => {
                setSweeping(true);
                setSweepFeedback(null);
                const res = await runRetentionSweep();
                setSweeping(false);
                setSweepFeedback(
                  res.ok
                    ? { ok: true, msg: `Sweep removed ${res.body?.deleted ?? 0} rows.` }
                    : { ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` },
                );
              }}
            >
              {sweeping ? 'Sweeping…' : 'Clean up now'}
            </button>
            {sweepFeedback && (
              <span className={`form-feedback ${sweepFeedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {sweepFeedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="Ports">
        <div className="health-row">
          <div className="kv"><span className="k">HTTP (web/API)</span><span className="v">{settings?.httpPort ?? '—'}</span></div>
          <div className="kv"><span className="k">Streaming (TLS)</span><span className="v">{settings?.tlsPort ?? '—'}</span></div>
          <div className="kv"><span className="k">Plaintext CoT</span><span className="v">{settings?.tcpPort ?? '—'}</span></div>
          <div className="kv"><span className="k">Cert Enroll</span><span className="v">{settings?.enrollPort ?? '—'}</span></div>
          <div className="kv"><span className="k">Secure API</span><span className="v">{settings?.secureApiPort ?? '—'}</span></div>
        </div>
      </Panel>
    </>
  );
}
