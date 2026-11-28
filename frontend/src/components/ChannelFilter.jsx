// Channel visibility list for the roster's CHANNELS tab: every channel (plus
// an "Unassigned / Default" pseudo-entry) as a member-style row with a
// show/hide eye. Hidden channels suppress their CoT from the map (App unions
// this with the mission-hide set). State lives in the channelfilter store
// (persisted); this is purely presentation.
//
// Rows carry a right-click menu (same member-menu portal pattern as the
// roster's member/mission menus): show/hide, show only this, show all.

import { useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import {
  UNASSIGNED,
  useHiddenChannels,
  toggleChannel,
  setHiddenChannels,
} from '../channelfilter.js';

export default function ChannelFilter({ channels, extra }) {
  const hidden = useHiddenChannels();
  const names = (channels ?? []).map((c) => c.name);
  // `extra` = feed-style channels (_AIS_, import batches…) learned from live
  // frames rather than the server list — same rows, underscores stripped for
  // display (the raw name is what the hide set and uid→channels map carry).
  const extras = (extra ?? []).filter((n) => !names.includes(n));
  const entries = [...names, ...extras, UNASSIGNED];
  const [menu, setMenu] = useState(null); // { value, label, x, y } | null

  useEffect(() => {
    if (!menu) return undefined;
    // Ignore events in the same tick as the opening right-click (the
    // contextmenu's own mousedown/up would otherwise close it instantly).
    const openedAt = Date.now();
    const maybeClose = (e) => {
      if (Date.now() - openedAt < 50) return;
      if (!e.target.closest?.('.member-menu')) setMenu(null);
    };
    const onKey = (e) => {
      if (e.key === 'Escape') setMenu(null);
    };
    const onResize = () => setMenu(null);
    window.addEventListener('pointerdown', maybeClose, true);
    window.addEventListener('keydown', onKey);
    window.addEventListener('resize', onResize);
    return () => {
      window.removeEventListener('pointerdown', maybeClose, true);
      window.removeEventListener('keydown', onKey);
      window.removeEventListener('resize', onResize);
    };
  }, [menu]);

  const Row = ({ value, label }) => {
    const isHidden = hidden.includes(value);
    return (
      <div
        className="member obj-row"
        onContextMenu={(e) => {
          e.preventDefault();
          setMenu({ value, label, x: e.clientX, y: e.clientY });
        }}
      >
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
      {extras.map((n) => (
        <Row key={n} value={n} label={n.replace(/_/g, '') || n} />
      ))}
      <Row value={UNASSIGNED} label="Unassigned / Default" />
      {menu && createPortal(
        (() => {
          const isHidden = hidden.includes(menu.value);
          const act = (fn) => () => {
            fn();
            setMenu(null);
          };
          return (
            <div
              className="member-menu"
              style={{
                left: Math.min(menu.x, window.innerWidth - 200),
                top: Math.min(menu.y, window.innerHeight - 180),
              }}
            >
              <div className="member-menu__head">{menu.label}</div>
              <button
                type="button"
                className="member-menu__item"
                onClick={act(() => toggleChannel(menu.value))}
              >
                {isHidden ? '◉ Show on map' : '◌ Hide on map'}
              </button>
              <button
                type="button"
                className="member-menu__item"
                onClick={act(() => setHiddenChannels(entries.filter((n) => n !== menu.value)))}
              >
                ⊙ Show only this channel
              </button>
              <button
                type="button"
                className="member-menu__item"
                onClick={act(() => setHiddenChannels([]))}
              >
                ◎ Show all channels
              </button>
            </div>
          );
        })(),
        document.body,
      )}
    </>
  );
}
