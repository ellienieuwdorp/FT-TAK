// Searchable Geofabrik-region combobox — a themed dropdown (.studio-combo,
// shared with the ACL "+ Add member" combo) instead of the browser's native
// <datalist> popup, which doesn't match the app's dark theme. Accepts any
// typed value, not just a preset — Geofabrik knows paths presets don't list
// (e.g. "europe/netherlands", "us/texas").
import { useState } from 'react';

export default function RegionCombo({ value, onChange, presets, placeholder, disabled }) {
  const [open, setOpen] = useState(false);
  const q = value.trim().toLowerCase();
  const matches = q ? presets.filter((r) => r.includes(q)) : presets;

  return (
    <div className="studio-combo">
      <input
        className="field__input"
        value={value}
        placeholder={placeholder}
        disabled={disabled}
        onFocus={() => setOpen(true)}
        onBlur={() => setTimeout(() => setOpen(false), 120)}
        onChange={(e) => { onChange(e.target.value); setOpen(true); }}
        onKeyDown={(e) => {
          if (e.key === 'Enter') {
            const first = matches[0];
            if (first) { e.preventDefault(); onChange(first); setOpen(false); }
          } else if (e.key === 'Escape') {
            setOpen(false);
          }
        }}
      />
      {open && (
        <div className="studio-combo__menu">
          {matches.map((r) => (
            <button
              key={r}
              type="button"
              className="studio-combo__opt"
              onMouseDown={(e) => { e.preventDefault(); onChange(r); setOpen(false); }}
            >
              {r}
            </button>
          ))}
          {matches.length === 0 && (
            <div className="studio-combo__empty">No preset match — “{value.trim()}” is used as a custom Geofabrik area.</div>
          )}
        </div>
      )}
    </div>
  );
}
