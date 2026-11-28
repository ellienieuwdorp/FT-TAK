// Bottom tab bar for the mobile shell: switches between the full-screen Chat
// view (route "/") and the Admin console ("/admin"). Rendered only on phones;
// admins get both tabs, non-admins get Chat only (the admin console gates
// itself and would just bounce them back).

import { NavLink } from 'react-router-dom';

export default function MobileTabBar({ isAdmin }) {
  return (
    <nav className="mtabs" aria-label="Sections">
      <NavLink to="/" end className={({ isActive }) => `mtabs__tab ${isActive ? 'mtabs__tab--active' : ''}`}>
        <span className="mtabs__icon" aria-hidden>💬</span>
        Chat
      </NavLink>
      {isAdmin && (
        <NavLink to="/admin" className={({ isActive }) => `mtabs__tab ${isActive ? 'mtabs__tab--active' : ''}`}>
          <span className="mtabs__icon" aria-hidden>⚙</span>
          Admin
        </NavLink>
      )}
    </nav>
  );
}
