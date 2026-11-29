// Gear-icon panel with the operator map defaults: fallback basemap, default
// shape fill opacity, callsign labels, and standby-device visibility. Values
// persist to localStorage (fttak.settings.*) through the settings store and
// apply live — the map and roster subscribe via useSettings().

import { useEffect, useRef, useState } from 'react';
import { CheckField, SelectField } from './Field.jsx';
import { saveSettings, useSettings } from '../settings.js';

const BASEMAP_OPTIONS = [
  { value: 'street', label: 'Street' },
  { value: 'dark', label: 'Dark' },
  { value: 'satellite', label: 'Satellite' },
];

// 2D / 3D terrain / 3D+ (terrain + 3D models for every object). Used when the
// browser has no saved view yet — the in-map 2D/3D/3D+ button wins after that.
const MAP_MODE_OPTIONS = [
  { value: '2d', label: '2D' },
  { value: '3d', label: '3D terrain' },
  { value: '3dplus', label: '3D+ (terrain + 3D models)' },
];

export default function MapSettings() {
  const [open, setOpen] = useState(false);
  const settings = useSettings();
  const rootRef = useRef(null);

  // Dismiss on click-away or Escape.
  useEffect(() => {
    if (!open) return undefined;
    const onDown = (e) => {
      if (!rootRef.current?.contains(e.target)) setOpen(false);
    };
    const onKey = (e) => {
      if (e.key === 'Escape') setOpen(false);
    };
    window.addEventListener('mousedown', onDown);
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('mousedown', onDown);
      window.removeEventListener('keydown', onKey);
    };
  }, [open]);

  return (
    <div className="map-settings" ref={rootRef}>
      <button
        type="button"
        className={`map-tool ${open ? 'map-tool--active' : ''}`}
        onClick={() => setOpen((v) => !v)}
        title="Map settings"
        aria-label="Map settings"
      >
        ⚙
      </button>
      {open && (
        <div className="map-settings__panel">
          <div className="map-settings__title">Map Settings</div>
          <SelectField
            label="Default basemap"
            value={settings.basemap}
            onChange={(v) => saveSettings({ basemap: v })}
            options={BASEMAP_OPTIONS}
          />
          <SelectField
            label="Default view mode"
            value={settings.defaultMapMode}
            onChange={(v) => saveSettings({ defaultMapMode: v })}
            options={MAP_MODE_OPTIONS}
          />
          <label className="field">
            <span className="field__label">Shape fill opacity · {settings.fillOpacity}%</span>
            <input
              className="range"
              type="range"
              min={10}
              max={100}
              step={5}
              value={settings.fillOpacity}
              onChange={(e) => saveSettings({ fillOpacity: Number(e.target.value) })}
            />
          </label>
          <label className="field">
            <span className="field__label">Object size · {settings.markerSize}%</span>
            <input
              className="range"
              type="range"
              min={50}
              max={200}
              step={10}
              value={settings.markerSize}
              onChange={(e) => saveSettings({ markerSize: Number(e.target.value) })}
            />
          </label>
          <label className="field">
            <span className="field__label">Label size · {settings.labelSize}%</span>
            <input
              className="range"
              type="range"
              min={50}
              max={200}
              step={10}
              value={settings.labelSize}
              onChange={(e) => saveSettings({ labelSize: Number(e.target.value) })}
            />
          </label>
          <label className="field">
            <span className="field__label">Track labels from zoom · {settings.trackLabelZoom}</span>
            <input
              className="range"
              type="range"
              min={3}
              max={14}
              step={1}
              value={settings.trackLabelZoom}
              onChange={(e) => saveSettings({ trackLabelZoom: Number(e.target.value) })}
            />
          </label>
          <label className="field">
            <span className="field__label">Render distance · {settings.renderDistanceKm} km</span>
            <input
              className="range"
              type="range"
              min={5}
              max={200}
              step={5}
              value={settings.renderDistanceKm}
              onChange={(e) => saveSettings({ renderDistanceKm: Number(e.target.value) })}
            />
          </label>
          <CheckField
            label="Show callsign labels"
            checked={settings.showLabels}
            onChange={(v) => saveSettings({ showLabels: v })}
          />
          <CheckField
            label="Show standby devices"
            checked={settings.showStandby}
            onChange={(v) => saveSettings({ showStandby: v })}
          />
        </div>
      )}
    </div>
  );
}
