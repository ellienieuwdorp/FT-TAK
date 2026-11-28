// Full-screen login. Shown once the server is configured but no valid session
// token is present. On success the parent re-probes /api/me and renders the app.

import { useState } from 'react';
import { login } from '../api.js';
import { Field } from '../components/Field.jsx';
import { loadServerDefaults } from '../settings.js';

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
  width: 'min(420px, 92vw)',
  background: 'var(--surface-panel)',
  border: '1px solid var(--border-panel)',
  borderRadius: 4,
  padding: '28px 32px 32px',
};

export default function Login({ onSuccess }) {
  const [form, setForm] = useState({ username: '', password: '' });
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState(null);

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setErr(null);
    const res = await login(form.username.trim(), form.password);
    setBusy(false);
    if (res.ok) {
      loadServerDefaults(); // app-start fetch 401s pre-auth; retry now we have a token
      onSuccess();
    } else {
      setErr(res.body?.error || `Sign-in failed (HTTP ${res.status || '—'}).`);
    }
  };

  return (
    <div style={shell}>
      <div style={card}>
        <div style={{ display: 'flex', alignItems: 'center', gap: 12, marginBottom: 20 }}>
          <img src="/frost-logo.png" alt="Frost" style={{ height: 34 }} />
          <div style={{ fontFamily: 'var(--font-label), sans-serif', fontWeight: 700, letterSpacing: '1.5px', fontSize: 19 }}>
            FT-TAK <span className="accent">//</span> CTRL
          </div>
        </div>
        <h2 style={{ fontFamily: 'var(--font-display), serif', margin: '0 0 16px' }}>Sign in</h2>
        <form className="form" onSubmit={submit}>
          <Field label="Username" value={form.username} onChange={(v) => setForm({ ...form, username: v })} placeholder="admin" required />
          <Field label="Password" type="password" value={form.password} onChange={(v) => setForm({ ...form, password: v })} placeholder="••••••••" required />
          <div className="form-actions" style={{ marginTop: 8 }}>
            <button className="btn" type="submit" disabled={busy || !form.username.trim() || !form.password}>
              {busy ? 'Signing in…' : 'Sign in'}
            </button>
            {err && <span className="form-feedback form-feedback--error">{err}</span>}
          </div>
        </form>
      </div>
    </div>
  );
}
