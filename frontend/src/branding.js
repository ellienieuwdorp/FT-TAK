// Branding + theme. FT-TAK is a single white-label product (no /api/branding
// endpoint), so the wordmark is a constant; the only runtime choice is the
// light/dark theme, persisted to localStorage and applied as a data attribute
// on <html> — same pattern as the FT-ESS frontend.

import { useEffect, useState } from 'react';

const THEME_KEY = 'fttak.theme';

export const BRANDING = {
  name: 'FT-TAK',
  wordmark: 'FT-TAK // CTRL',
  tagline: 'Frost Team Awareness Kit — Control Surface',
  accent: '#00928f',
  accentHover: '#269d9d',
  defaultTheme: 'dark',
};

export function applyTheme(theme) {
  document.documentElement.dataset.theme = theme === 'light' ? 'light' : 'dark';
}

/** Manages the persisted light/dark theme choice. */
export function useTheme() {
  const [theme, setThemeState] = useState(
    () => localStorage.getItem(THEME_KEY) || BRANDING.defaultTheme
  );

  useEffect(() => {
    applyTheme(theme);
  }, [theme]);

  const setTheme = (next) => {
    localStorage.setItem(THEME_KEY, next);
    setThemeState(next);
  };
  const toggleTheme = () => setTheme(theme === 'dark' ? 'light' : 'dark');

  return { theme, setTheme, toggleTheme };
}
