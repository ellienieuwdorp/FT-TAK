// Admin console shell: a Lato-uppercase left nav with icon+label items and a
// scrolling content outlet. The "Map" item jumps back to the operator view.
// Access is gated — an explicitly non-admin principal is bounced to the map.
// A search box at the top filters the nav for consoles that have grown long.

import { memo, useEffect, useState } from 'react';
import { Link, NavLink, Navigate, Outlet } from 'react-router-dom';
import { getRestartPending, restartServer } from '../api.js';
import { useConfirm } from './ConfirmDialog.jsx';

/** Amber banner shown when a saved change (cert/port) needs a server restart,
 *  with a one-click admin restart (docker auto-restarts the container). */
function RestartBanner() {
  const confirm = useConfirm();
  const [pending, setPending] = useState(false);
  const [state, setState] = useState(null); // null | 'restarting'
  useEffect(() => {
    let alive = true;
    const check = async () => {
      const r = await getRestartPending();
      if (alive && r) setPending(!!r.pending);
    };
    check();
    const t = setInterval(check, 30000);
    return () => { alive = false; clearInterval(t); };
  }, []);
  if (!pending) return null;
  const doRestart = async () => {
    if (!(await confirm('Restart the server now? Clients reconnect automatically.'))) return;
    setState('restarting');
    await restartServer();
    setTimeout(() => window.location.reload(), 8000);
  };
  return (
    <div style={{
      display: 'flex', alignItems: 'center', gap: 12, padding: '8px 14px',
      background: 'rgba(245,158,11,0.12)', borderBottom: '1px solid #f59e0b', color: '#f59e0b', fontSize: 13,
    }}>
      <span style={{ flex: 1 }}>
        ⚠ A saved change (certificate / port) requires a server restart to take effect.
      </span>
      <button type="button" className="btn btn--sm" onClick={doRestart} disabled={state === 'restarting'}>
        {state === 'restarting' ? 'Restarting… page reloads shortly' : 'Restart server'}
      </button>
    </div>
  );
}

const NAV = [
  { to: '/admin', end: true, icon: '◧', label: 'Dashboard' },
  { to: '/admin/missions', icon: '◆', label: 'Missions' },
  { to: '/admin/federations', icon: '⇄', label: 'Federations' },
  { to: '/admin/datapackages', icon: '▣', label: 'Data Packages' },
  { to: '/admin/import', icon: '⬇', label: 'Import' },
  { to: '/admin/mapsources', icon: '▦', label: 'Map Sources' },
  { to: '/admin/mapstudio', icon: '🗺', label: 'Map Studio' },
  { to: '/admin/offlinemaps', icon: '▧', label: 'Offline Maps' },
  { to: '/admin/elevation', icon: '⛰', label: 'Elevation' },
  { to: '/admin/packages', icon: '⇣', label: 'Packages' },
  { to: '/admin/profiles', icon: '☰', label: 'Device Profiles' },
  { to: '/admin/users', icon: '☖', label: 'Users' },
  { to: '/admin/access', icon: '⚿', label: 'Access Control' },
  { to: '/admin/dispatch', icon: '⌖', label: 'Dispatch' },
  { to: '/admin/apikeys', icon: '⚷', label: 'API Keys' },
  { to: '/admin/network', icon: '⛨', label: 'Network' },
  { to: '/admin/security-map', icon: '◈', label: 'Security Map' },
  { to: '/admin/security', icon: '🛡', label: 'Certificates' },
  { to: '/admin/plugins', icon: '⚙', label: 'Plugins' },
  { to: '/admin/mediamtx', icon: '🎥', label: 'MediaMTX' },
  { to: '/admin/development', icon: '⚒', label: 'Development' },
  { to: '/admin/logs', icon: '≣', label: 'Logs' },
  { to: '/admin/docs', icon: '📖', label: 'Docs' },
  { to: '/admin/devices', icon: '▤', label: 'EUDs' },
  { to: '/admin/meshtastic', icon: '⌁', label: 'Meshtastic' },
  { to: '/admin/gateways', icon: '⟟', label: 'Gateways' },
  { to: '/admin/geofences', icon: '⬡', label: 'Geofences' },
  { to: '/admin/alerts', icon: '⚠', label: 'Alerts' },
  { to: '/admin/casevac', icon: '✚', label: 'CasEvac' },
  { to: '/admin/videos', icon: '▷', label: 'Video Streams' },
  { to: '/admin/recordings', icon: '⏺', label: 'Video Recordings' },
  { to: '/admin/schedules', icon: '⏱', label: 'Schedules' },
  { to: '/admin/settings', icon: '⛭', label: 'Settings' },
];

// Memoised: App re-renders on every live CoT frame, and without the memo the
// whole rail (search box + ~25 NavLinks) re-rendered each time — which read as
// sidebar flicker during mouse movement and navigation. The rail has no props,
// owns its search state, and NavLink tracks route changes itself.
const AdminNav = memo(function AdminNav() {
  const [search, setSearch] = useState('');
  const query = search.trim().toLowerCase();
  const items = query ? NAV.filter((item) => item.label.toLowerCase().includes(query)) : NAV;

  return (
    <nav className="admin__nav" aria-label="Admin">
        <div className="admin__nav-group">Console</div>
        <input
          className="field__input"
          style={{ margin: '0 12px 8px', width: 'calc(100% - 24px)' }}
          type="search"
          placeholder="Search menu…"
          aria-label="Search menu"
          value={search}
          onChange={(e) => setSearch(e.target.value)}
        />
        {/* The Map item leaves the admin area entirely. */}
        <Link to="/" className="admin__nav-item" title="Map">
          <span className="admin__nav-icon">◉</span>
          Map
        </Link>
        {items.map((item) => (
          <NavLink
            key={item.to}
            to={item.to}
            end={item.end}
            title={item.label}
            className={({ isActive }) =>
              `admin__nav-item ${isActive ? 'admin__nav-item--active' : ''}`
            }
          >
            <span className="admin__nav-icon">{item.icon}</span>
            {item.label}
          </NavLink>
        ))}
        {(!query || 'api docs swagger'.includes(query)) && (
          <a href="/api/docs" target="_blank" rel="noreferrer" className="admin__nav-item">
            <span className="admin__nav-icon">⧉</span>
            API Docs
          </a>
        )}
    </nav>
  );
});

export default function AdminLayout({ me }) {
  // Only administrators get the console; operators/viewers are sent to the map.
  if (me && me.role && me.role !== 'administrator') {
    return <Navigate to="/" replace />;
  }

  return (
    <div className="admin">
      <AdminNav />
      <div className="admin__content">
        <RestartBanner />
        <Outlet />
      </div>
    </div>
  );
}
