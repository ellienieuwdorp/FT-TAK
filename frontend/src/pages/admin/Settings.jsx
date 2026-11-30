// Server settings. Currently the public base hostname that gets baked into
// anything generated server-side (TAK data packages' connectString, links).
//   GET /api/settings
//   PUT /api/settings { baseHostname }

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import { Field, CheckField, SelectField } from '../../components/Field.jsx';
import { getSettings, updateSettings, runRetentionSweep, getMapDefaults, saveMapDefaults } from '../../api.js';
import { SETTING_DEFAULTS } from '../../settings.js';

// Control metadata for the "Map Defaults" panel, mirroring the operator
// MapSettings gear panel. Keys missing here still render (a generic checkbox /
// number / text input based on the built-in default's type), so new settings
// keys appear automatically.
const MAP_DEFAULT_CONTROLS = {
  basemap: {
    label: 'Default basemap',
    control: 'select',
    options: [
      { value: 'street', label: 'Street' },
      { value: 'dark', label: 'Dark' },
      { value: 'satellite', label: 'Satellite' },
    ],
  },
  defaultMapMode: {
    label: 'Default view mode',
    control: 'select',
    options: [
      { value: '2d', label: '2D' },
      { value: '3d', label: '3D terrain' },
      { value: '3dplus', label: '3D+ (terrain + 3D models)' },
    ],
  },
  fillOpacity: { label: 'Shape fill opacity', control: 'range', min: 10, max: 100, step: 5, unit: '%' },
  markerSize: { label: 'Object size', control: 'range', min: 50, max: 200, step: 10, unit: '%' },
  labelSize: { label: 'Label size', control: 'range', min: 50, max: 200, step: 10, unit: '%' },
  trackLabelZoom: { label: 'Track labels from zoom', control: 'range', min: 3, max: 14, step: 1, unit: '' },
  renderDistanceKm: { label: 'Render distance', control: 'range', min: 5, max: 200, step: 5, unit: ' km' },
  showLabels: { label: 'Show callsign labels', control: 'check' },
  showStandby: { label: 'Show standby devices', control: 'check' },
};

/** One map-default control: metadata-driven, with a type-based generic fallback. */
function MapDefaultControl({ k, value, onChange }) {
  const meta = MAP_DEFAULT_CONTROLS[k];
  const builtin = SETTING_DEFAULTS[k];
  if (meta?.control === 'select') {
    return <SelectField label={meta.label} value={value} onChange={onChange} options={meta.options} />;
  }
  if (meta?.control === 'range') {
    return (
      <label className="field">
        <span className="field__label">{meta.label} · {value}{meta.unit}</span>
        <input
          className="range"
          type="range"
          min={meta.min}
          max={meta.max}
          step={meta.step}
          value={value}
          onChange={(e) => onChange(Number(e.target.value))}
        />
      </label>
    );
  }
  if (meta?.control === 'check' || typeof builtin === 'boolean' || typeof value === 'boolean') {
    return <CheckField label={meta?.label || k} checked={!!value} onChange={onChange} />;
  }
  if (typeof builtin === 'number' || typeof value === 'number') {
    return <Field label={meta?.label || k} type="number" value={String(value)} onChange={onChange} />;
  }
  return <Field label={meta?.label || k} value={String(value ?? '')} onChange={onChange} />;
}

/**
 * Server-wide defaults for the operator map settings. Saved as a flat object
 * to /api/map-defaults; every browser uses these in place of the built-in
 * fallbacks for any setting its user hasn't overridden locally (changing a
 * value in the map's gear panel is the override).
 */
function MapDefaultsPanel() {
  const [values, setValues] = useState(null); // null until the stored defaults load
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    (async () => {
      const stored = await getMapDefaults();
      // Built-ins seed the form; stored server defaults overlay them. Unknown
      // stored keys (from a newer frontend) are kept so saving round-trips them.
      setValues({ ...SETTING_DEFAULTS, ...(stored && typeof stored === 'object' ? stored : {}) });
    })();
  }, []);

  const save = async (e) => {
    e.preventDefault();
    if (!values) return;
    setBusy(true);
    setFeedback(null);
    // Coerce by the built-in default's type (generic number inputs yield strings).
    const body = Object.fromEntries(
      Object.entries(values).map(([k, v]) => {
        const builtin = SETTING_DEFAULTS[k];
        if (typeof builtin === 'number' && typeof v !== 'number') {
          const n = Number(v);
          return [k, Number.isFinite(n) ? n : builtin];
        }
        return [k, v];
      }),
    );
    const res = await saveMapDefaults(body);
    setBusy(false);
    if (res.ok) {
      if (res.body && typeof res.body === 'object') setValues({ ...SETTING_DEFAULTS, ...res.body });
      setFeedback({ ok: true, msg: 'Map defaults saved.' });
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  return (
    <Panel title="Map Defaults (operator view)">
      <form className="form" onSubmit={save}>
        <p className="note">
          Server-wide defaults for the operator map (the gear panel on the map). Every browser uses
          these until its user changes a setting locally — a local change always wins on that
          browser. Applies on the next page load; no restart needed.
        </p>
        {values === null ? (
          <p className="note">Loading current defaults…</p>
        ) : (
          Object.keys(values).map((k) => (
            <MapDefaultControl
              key={k}
              k={k}
              value={values[k]}
              onChange={(v) => setValues((prev) => ({ ...prev, [k]: v }))}
            />
          ))
        )}
        <div className="form-actions">
          <button className="btn" type="submit" disabled={busy || values === null}>
            {busy ? 'Saving…' : 'Save Map Defaults'}
          </button>
          {feedback && (
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {feedback.msg}
            </span>
          )}
        </div>
      </form>
    </Panel>
  );
}

export default function Settings() {
  const [settings, setSettings] = useState(null);
  const [baseHostname, setBaseHostname] = useState('');
  const [certValidityDays, setCertValidityDays] = useState('730');
  const [retention, setRetention] = useState({ enabled: true, days: '7', keepLatest: true, sweepMinutes: '60', maxPoints: '0' });
  const [enrollCert, setEnrollCert] = useState({ type: 'selfsigned', certFile: '', keyFile: '' });
  const [deployMapsOnEnrollment, setDeployMapsOnEnrollment] = useState(true);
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
        setDeployMapsOnEnrollment(s.enrollmentDeployMapSources ?? true);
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
      enrollmentDeployMapSources: deployMapsOnEnrollment,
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
          <CheckField
            label="Deploy map sources to ATAK on enrollment"
            checked={deployMapsOnEnrollment}
            onChange={setDeployMapsOnEnrollment}
          />
          <p className="note">
            Bundles Admin → Map Sources into the enrollment profile so a freshly enrolled device
            imports the same basemaps as the web map. Only applies at enrollment, not on every
            reconnect; individual sources can also be excluded from Admin → Map Sources.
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

      <MapDefaultsPanel />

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
