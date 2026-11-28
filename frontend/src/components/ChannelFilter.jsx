// Channel visibility list for the roster's CHANNELS tab: every channel (plus
// an "Unassigned / Default" pseudo-entry) as a member-style row with a
// show/hide eye. Hidden channels suppress their CoT from the map (App unions
// this with the mission-hide set). State lives in the channelfilter store
// (persisted); this is purely presentation.

import { UNASSIGNED, useHiddenChannels, toggleChannel } from '../channelfilter.js';

export default function ChannelFilter({ channels }) {
  const hidden = useHiddenChannels();
  const names = (channels ?? []).map((c) => c.name);

  const Row = ({ value, label }) => {
    const isHidden = hidden.includes(value);
    return (
      <div className="member obj-row">
        <span className="member__avatar obj-chip">
          <span
            className="obj-chip__swatch"
            style={{ background: isHidden ? '#64748b' : '#38bdf8' }}
          />
        </span>
        <div className="member__main">
          <div className="member__name">{label}</div>
          <div className="member__meta">
            <span className="obj-row__type">
              {value === UNASSIGNED ? 'default lane' : 'channel'}
            </span>
            <span className="member__sep">•</span>
            <span>{isHidden ? 'HIDDEN FROM MAP' : 'VISIBLE'}</span>
          </div>
        </div>
        <div className="obj-actions">
          <button
            type="button"
            className={`obj-btn ${isHidden ? '' : 'obj-btn--active'}`}
            title={isHidden ? 'Hidden from map — click to show' : 'Shown on map — click to hide'}
            aria-label={`${isHidden ? 'Show' : 'Hide'} channel ${label} on the map`}
            onClick={() => toggleChannel(value)}
          >
            {isHidden ? '◌' : '◉'}
          </button>
        </div>
      </div>
    );
  };

  return (
    <>
      {names.map((n) => (
        <Row key={n} value={n} label={n} />
      ))}
      <Row value={UNASSIGNED} label="Unassigned / Default" />
    </>
  );
}
