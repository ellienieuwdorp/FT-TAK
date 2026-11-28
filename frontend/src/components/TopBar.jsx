// The persistent top bar: FT-TAK wordmark, the Operator <-> Admin pivot
// (admins only), the realtime connection indicator, a light/dark toggle, and
// the signed-in principal.

import { Link, useLocation } from 'react-router-dom';
import { BRANDING } from '../branding.js';

const CONN_LABEL = {
  connected: 'live link',
  connecting: 'connecting',
  reconnecting: 'reconnecting',
  disconnected: 'offline',
};

const CONN_DOT = {
  connected: 'conn__dot--connected',
  connecting: 'conn__dot--connecting',
  reconnecting: 'conn__dot--reconnecting',
  disconnected: 'conn__dot--disconnected',
};

/** Splits the wordmark on "//" so the slashes take the teal accent. */
function Wordmark({ text }) {
  const idx = (text ?? '').indexOf('//');
  if (idx < 0) return <>{text}</>;
  return (
    <>
      {text.slice(0, idx)}
      <span className="accent">//</span>
      {text.slice(idx + 2)}
    </>
  );
}

export default function TopBar({ connState, me, theme, onToggleTheme, onLogout }) {
  const { pathname } = useLocation();
  const inAdmin = pathname.startsWith('/admin');
  const isAdmin = me?.role === 'administrator';

  return (
    <header className="topbar">
      <Link
        to="/"
        className="topbar__brand"
        style={{ display: 'flex', flexDirection: 'row', alignItems: 'center', gap: 14, textDecoration: 'none' }}
      >
        <img
          src="/frost-logo.png"
          alt="Frost Technologies"
          className="topbar__logo"
          style={{ height: 38, width: 'auto', display: 'block', flex: '0 0 auto' }}
        />
        <div style={{ display: 'flex', flexDirection: 'column' }}>
          <div className="topbar__wordmark">
            <Wordmark text={BRANDING.wordmark} />
          </div>
          <div className="topbar__sub">{BRANDING.tagline}</div>
        </div>
      </Link>

      {isAdmin && (
        <nav className="mode-switch" aria-label="View">
          <Link
            to="/"
            className={`mode-switch__link ${!inAdmin ? 'mode-switch__link--active' : ''}`}
          >
            Operator
          </Link>
          <Link
            to="/admin"
            className={`mode-switch__link ${inAdmin ? 'mode-switch__link--active' : ''}`}
          >
            Admin
          </Link>
        </nav>
      )}

      <div className="topbar__spacer" />

      <span className="conn" title={`Realtime hub: ${connState}`}>
        <span className={`conn__dot ${CONN_DOT[connState] ?? 'conn__dot--disconnected'}`} />
        {CONN_LABEL[connState] ?? 'offline'}
      </span>

      <button
        type="button"
        className="theme-toggle"
        onClick={onToggleTheme}
        title={`Switch to ${theme === 'dark' ? 'light' : 'dark'} theme`}
        aria-label="Toggle colour theme"
      >
        {theme === 'dark' ? '☀' : '☾'}
      </button>

      {me?.username && (
        <span className="topbar__user" title={me.username}>
          {me.username}
          {me.role && <span className="topbar__user-role">{me.role}</span>}
        </span>
      )}

      {onLogout && me?.authenticated && (
        <button type="button" className="btn btn--ghost btn--sm" onClick={onLogout} title="Sign out">
          Sign out
        </button>
      )}
    </header>
  );
}
