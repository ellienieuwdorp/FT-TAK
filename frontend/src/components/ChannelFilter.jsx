// Operator-view channel visibility control: a toolbar toggle that opens a
// dropdown listing the available channels (plus an "Unassigned / Default"
// pseudo-entry) each with a show/hide eye. Hidden channels suppress their
// CoT from the map (App unions this with the mission-hide set). State lives
// in the channelfilter store (persisted); this is purely presentation.

import { useEffect, useRef, useState } from 'react';
import { UNASSIGNED, useHiddenChannels, toggleChannel } from '../channelfilter.js';

export default function ChannelFilter({ channels }) {
  const [open, setOpen] = useState(false);
  const hidden = useHiddenChannels();
  const rootRef = useRef(null);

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

  const names = (channels ?? []).map((c) => c.name);
  const entries = [...names, UNASSIGNED];
  const hiddenCount = hidden.length;

  const Row = ({ value, label }) => {
    const isHidden = hidden.includes(value);
    return (
      <button type="button" className="chanfilter__row" onClick={() => toggleChannel(value)}>
        <span className={`obj-btn ${isHidden ? '' : 'obj-btn--active'}`} aria-hidden>
          {isHidden ? '◌' : '◉'}
        </span>
        <span className="chanfilter__name">{label}</span>
      </button>
    );
  };

  return (
    <div className="chanfilter" ref={rootRef}>
      <button
        type="button"
        className={`map-tool ${open || hiddenCount > 0 ? 'map-tool--active' : ''}`}
        onClick={() => setOpen((v) => !v)}
        title={hiddenCount > 0 ? `Channel visibility · ${hiddenCount} hidden` : 'Channel visibility'}
        aria-label="Channel visibility"
      >
        ⏢
        {hiddenCount > 0 && <span className="map-tool__badge">{hiddenCount}</span>}
      </button>
      {open && (
        <div className="chanfilter__panel">
          <div className="chanfilter__title">Channel Visibility</div>
          {names.map((n) => (
            <Row key={n} value={n} label={n} />
          ))}
          <Row value={UNASSIGNED} label="Unassigned / Default" />
        </div>
      )}
    </div>
  );
}
