// Map legend: a rail toggle that opens a key for everything the map draws —
// team-member arrows, affiliation colours for markers/tracks, the special
// glyphs (casevac, alerts), shapes, and the stale/selected states. Pure
// presentation; the swatch colours come from the same tables the renderer
// uses so the legend can't drift from the map.

import { useEffect, useRef, useState } from 'react';
import { AFFIL_COLOR, STANDBY_COLOR } from '../format.js';

function Dot({ color }) {
  return <span className="maplegend__dot" style={{ background: color }} aria-hidden />;
}

function ArrowSwatch({ color }) {
  return (
    <svg className="maplegend__arrow" viewBox="0 0 20 20" aria-hidden>
      <path d="M10 2 L16 17 L10 13 L4 17 Z" fill={color} stroke="rgba(0,0,0,.45)" strokeWidth="1" />
    </svg>
  );
}

export default function MapLegend() {
  const [open, setOpen] = useState(false);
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

  const Row = ({ swatch, label, hint }) => (
    <div className="maplegend__row">
      <span className="maplegend__swatch">{swatch}</span>
      <span className="maplegend__text">
        {label}
        {hint && <span className="maplegend__hint">{hint}</span>}
      </span>
    </div>
  );

  return (
    <div className="maplegend" ref={rootRef}>
      <button
        type="button"
        className={`map-rail__tool ${open ? 'map-rail__tool--active' : ''}`}
        onClick={() => setOpen((v) => !v)}
        title="Legend"
        aria-label="Legend"
      >
        ⓘ
      </button>
      {open && (
        <div className="maplegend__panel">
          <div className="chanfilter__title">Units</div>
          <Row
            swatch={<ArrowSwatch color="#00FFFF" />}
            label="Team member (EUD)"
            hint="arrow points along course · coloured by team"
          />
          <Row
            swatch={<ArrowSwatch color={STANDBY_COLOR} />}
            label="Standby / no recent report"
          />

          <div className="chanfilter__title maplegend__gap">Markers &amp; tracks</div>
          <Row swatch={<Dot color={AFFIL_COLOR.Friendly} />} label="Friendly" />
          <Row swatch={<Dot color={AFFIL_COLOR.Hostile} />} label="Hostile" />
          <Row
            swatch={<Dot color={AFFIL_COLOR.Neutral} />}
            label="Neutral"
            hint="AIS ships & ADS-B aircraft arrive neutral"
          />
          <Row swatch={<Dot color={AFFIL_COLOR.Unknown} />} label="Unknown" />
          <Row swatch={<Dot color="#00928f" />} label="Server / other" />

          <div className="chanfilter__title maplegend__gap">Special</div>
          <Row
            swatch={<span className="maplegend__glyph maplegend__glyph--casevac">✚</span>}
            label="CasEvac request"
          />
          <Row
            swatch={<span className="maplegend__glyph maplegend__glyph--alert">⚠</span>}
            label="Emergency / geofence breach"
          />
          <Row
            swatch={<span className="maplegend__shape" aria-hidden />}
            label="Drawing shape / route"
            hint="own colours, else affiliation"
          />

          <div className="chanfilter__title maplegend__gap">States</div>
          <Row
            swatch={<span style={{ opacity: 0.35 }}><Dot color={AFFIL_COLOR.Friendly} /></span>}
            label="Dimmed = stale"
            hint="past its report window"
          />
          <Row
            swatch={<span className="maplegend__selected"><Dot color={AFFIL_COLOR.Friendly} /></span>}
            label="Ring = selected"
          />
        </div>
      )}
    </div>
  );
}
