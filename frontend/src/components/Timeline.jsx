// Operator-view event replay — a DVR / security-camera scrubber.
//
// The window is fetched once, then indexed per uid (frames sorted by
// receivedAt). Scrubbing is the primary interaction: dragging the playhead (or
// clicking the track) reconstructs map state at that EXACT instant with a
// per-uid binary search (latest frame with receivedAt <= T, dropped if its
// stale time has passed) — O(uids·log n) per frame, smooth on drag. Play/pause
// + speed just animate the playhead left-to-right. The far-right edge is LIVE.
//
// Reconstructed state is emitted to the parent as { members, markers } ready
// for TakMap; null = live (the existing map-override wiring from batch 10).

import { useEffect, useMemo, useRef, useState } from 'react';
import { getHistoryRange, getHistory } from '../api.js';
import {
  affiliationColor,
  dateTime,
  hhmmss,
  isChatType,
  isPresenceType,
  isTaskingType,
} from '../format.js';

const SPEEDS = [1, 4, 16, 60];
const WINDOW_LIMIT = 20000;
const TICK_MS = 100;
const DEFAULT_SPAN_MS = 2 * 60 * 60 * 1000; // last 2h
const TRACK_H = 46;

function isoToLocal(iso) {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  const pad = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

function localToIso(local) {
  const d = new Date(local);
  return Number.isNaN(d.getTime()) ? null : d.toISOString();
}

/** A history frame → the member shape TakMap plots (lastPoint + lastSeen). */
function frameToMember(f) {
  return {
    uid: f.uid,
    callsign: f.callsign,
    teamName: f.teamName,
    teamRole: f.teamRole,
    affiliation: f.affiliation,
    platform: f.platform,
    battery: f.battery,
    lastPoint: { lat: f.lat, lon: f.lon, hae: f.hae },
    lastSeen: f.time ?? null,
  };
}

/** Index of the last entry whose time is <= T, or -1 (times ascending). */
function lastLE(times, T) {
  let lo = 0;
  let hi = times.length - 1;
  let res = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (times[mid] <= T) {
      res = mid;
      lo = mid + 1;
    } else {
      hi = mid - 1;
    }
  }
  return res;
}

/** Affiliation severity, so a dense histogram column shows its worst threat. */
const SEVERITY = { Hostile: 4, Unknown: 3, Suspect: 3, Neutral: 2, Friendly: 1 };

export default function Timeline({ onReplayChange }) {
  const [open, setOpen] = useState(false);
  const [range, setRange] = useState(null); // { earliest, latest }
  const [from, setFrom] = useState(null); // ISO
  const [to, setTo] = useState(null); // ISO
  const [uid, setUid] = useState('');
  const [frames, setFrames] = useState(null); // loaded window ([{receivedAt,frame}])
  const [loading, setLoading] = useState(false);
  const [playing, setPlaying] = useState(false);
  const [speed, setSpeed] = useState(4);
  const [playhead, setPlayhead] = useState(0); // ms
  const [hover, setHover] = useState(null); // ms under the cursor (tooltip)
  const [trackW, setTrackW] = useState(0);

  const trackRef = useRef(null);
  const canvasRef = useRef(null);
  const draggingRef = useRef(false);
  const playheadRef = useRef(playhead);
  playheadRef.current = playhead;
  const speedRef = useRef(speed);
  speedRef.current = speed;

  const fromMs = from ? Date.parse(from) : 0;
  const toMs = to ? Date.parse(to) : 0;
  const span = Math.max(1, toMs - fromMs);

  // Per-uid index: times[] ascending + the parallel frame[]. Built once per
  // loaded window — the backbone of instant scrubbing.
  const index = useMemo(() => {
    if (!frames) return null;
    const map = new Map();
    for (const row of frames) {
      const f = row?.frame;
      if (!f?.uid) continue;
      const t = Date.parse(row.receivedAt);
      if (Number.isNaN(t)) continue;
      let e = map.get(f.uid);
      if (!e) {
        e = { times: [], frames: [] };
        map.set(f.uid, e);
      }
      e.times.push(t);
      e.frames.push(f);
    }
    return map;
  }, [frames]);

  const atLive = !index || playhead >= toMs;
  const emitKeyRef = useRef(null);

  // Emit reconstructed state (or null = live) whenever the playhead moves —
  // but only when the reconstruction actually changed. Between frames the
  // playhead ticks (10 Hz during playback) select the same per-uid frames, and
  // re-emitting fresh arrays forces a full map reconcile each tick, which is
  // what made pins lag the canvas while dragging.
  useEffect(() => {
    if (!index || atLive) {
      emitKeyRef.current = null;
      onReplayChange(null);
      return;
    }
    const members = [];
    const markers = [];
    const key = [];
    for (const [uid, e] of index) {
      const i = lastLE(e.times, playhead);
      if (i < 0) continue;
      const f = e.frames[i];
      const st = Date.parse(f.stale);
      if (!Number.isNaN(st) && st < playhead) continue; // expired before T
      if (isChatType(f.type) || isTaskingType(f.type)) continue;
      key.push(uid, i);
      if (isPresenceType(f.type)) members.push(frameToMember(f));
      else markers.push(f);
    }

    const emitKey = key.join('|');
    if (emitKey === emitKeyRef.current) return; // same frames → nothing to redraw
    emitKeyRef.current = emitKey;
    onReplayChange({ members, markers, playhead });
  }, [index, playhead, atLive, onReplayChange]);

  // Default window (last 2h of the available range) on first open.
  useEffect(() => {
    if (!open || range) return;
    getHistoryRange().then((r) => {
      if (!r) return;
      setRange(r);
      const latestMs = Date.parse(r.latest);
      const earliestMs = Date.parse(r.earliest);
      if (!from) {
        const start = Number.isNaN(latestMs) ? r.earliest : new Date(Math.max(earliestMs, latestMs - DEFAULT_SPAN_MS)).toISOString();
        setFrom(start);
      }
      if (!to) setTo(r.latest);
    });
  }, [open, range, from, to]);

  // Track width (for the density canvas + tick spacing).
  useEffect(() => {
    if (!open) return undefined;
    const el = trackRef.current;
    if (!el) return undefined;
    const measure = () => setTrackW(el.clientWidth);
    measure();
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => ro.disconnect();
  }, [open, frames]);

  // Playback timer: advance the playhead by speed × real elapsed; park at LIVE.
  useEffect(() => {
    if (!playing) return undefined;
    let last = Date.now();
    const id = setInterval(() => {
      const now = Date.now();
      const next = playheadRef.current + (now - last) * speedRef.current;
      last = now;
      if (next >= toMs) {
        setPlayhead(toMs);
        setPlaying(false);
      } else {
        setPlayhead(next);
      }
    }, TICK_MS);
    return () => clearInterval(id);
  }, [playing, toMs]);

  // Draw the event-density heat strip (bucket per pixel column; colour by the
  // worst affiliation in the column so clusters are legible even when dense).
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const w = Math.max(1, trackW);
    const dpr = window.devicePixelRatio || 1;
    canvas.width = w * dpr;
    canvas.height = TRACK_H * dpr;
    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, TRACK_H);
    if (!frames || frames.length === 0 || span <= 1) return;

    const counts = new Int32Array(w);
    const sev = new Int32Array(w);
    const col = new Array(w).fill(null);
    let maxCount = 1;
    for (const row of frames) {
      const t = Date.parse(row.receivedAt);
      if (Number.isNaN(t)) continue;
      let x = Math.floor(((t - fromMs) / span) * w);
      if (x < 0) x = 0;
      if (x >= w) x = w - 1;
      counts[x] += 1;
      if (counts[x] > maxCount) maxCount = counts[x];
      const aff = row.frame?.affiliation;
      const s = SEVERITY[aff] ?? 0;
      if (s >= sev[x]) {
        sev[x] = s;
        col[x] = affiliationColor(aff);
      }
    }
    for (let x = 0; x < w; x += 1) {
      const c = counts[x];
      if (c === 0) continue;
      const h = Math.max(3, (Math.log1p(c) / Math.log1p(maxCount)) * TRACK_H);
      ctx.globalAlpha = 0.35 + 0.5 * (Math.log1p(c) / Math.log1p(maxCount));
      ctx.fillStyle = col[x] || '#00928f';
      ctx.fillRect(x, TRACK_H - h, 1, h);
    }
    ctx.globalAlpha = 1;
  }, [frames, fromMs, span, trackW]);

  const loadWindow = async () => {
    if (!from || !to) return;
    setLoading(true);
    setPlaying(false);
    const rows = await getHistory({ from, to, uid: uid.trim() || undefined, limit: WINDOW_LIMIT });
    setLoading(false);
    setFrames(Array.isArray(rows) ? rows : []);
    setPlayhead(Date.parse(to)); // start at LIVE (far right); scrub left into the past
  };

  const goLive = () => {
    setPlaying(false);
    setPlayhead(toMs);
  };

  const close = () => {
    setPlaying(false);
    setFrames(null);
    setOpen(false);
  };

  // Pointer → time, clamped to the window.
  const timeAtClientX = (clientX) => {
    const el = trackRef.current;
    if (!el) return playhead;
    const rect = el.getBoundingClientRect();
    const x = Math.min(Math.max(clientX - rect.left, 0), rect.width);
    return fromMs + (x / Math.max(1, rect.width)) * span;
  };

  const onTrackPointerDown = (e) => {
    draggingRef.current = true;
    e.currentTarget.setPointerCapture?.(e.pointerId);
    setPlaying(false);
    setPlayhead(timeAtClientX(e.clientX));
  };
  const onTrackPointerMove = (e) => {
    const t = timeAtClientX(e.clientX);
    setHover(t);
    if (draggingRef.current) setPlayhead(t);
  };
  const onTrackPointerUp = (e) => {
    draggingRef.current = false;
    e.currentTarget.releasePointerCapture?.(e.pointerId);
  };

  const pct = (t) => `${((Math.min(Math.max(t, fromMs), toMs) - fromMs) / span) * 100}%`;

  const ticks = useMemo(() => {
    if (!toMs || span <= 1) return [];
    const n = 6;
    const out = [];
    for (let i = 0; i <= n; i += 1) {
      const t = fromMs + (i / n) * span;
      out.push({ t, left: `${(i / n) * 100}%` });
    }
    return out;
  }, [fromMs, toMs, span]);

  if (!open) {
    return (
      <button type="button" className="timeline-launch" onClick={() => setOpen(true)} title="Event replay">
        ⏱ Timeline
      </button>
    );
  }

  const loaded = index != null;

  return (
    <section className={`dvr ${loaded && !atLive ? 'dvr--replay' : ''}`}>
      <div className="dvr__bar">
        <span className={`dvr__mode ${loaded && !atLive ? 'dvr__mode--replay' : ''}`}>
          {loaded && !atLive ? 'REPLAY' : 'LIVE'}
        </span>
        <span className="dvr__clock">
          {loaded && !atLive ? dateTime(new Date(playhead).toISOString()) : 'LIVE'}
        </span>

        <button
          type="button"
          className="dvr__play"
          disabled={!loaded}
          onClick={() => {
            if (playheadRef.current >= toMs) setPlayhead(fromMs); // restart from head when at LIVE
            setPlaying((v) => !v);
          }}
          aria-label={playing ? 'Pause' : 'Play'}
        >
          {playing ? '❚❚' : '►'}
        </button>
        <div className="dvr__speeds">
          {SPEEDS.map((sp) => (
            <button
              key={sp}
              type="button"
              className={`dvr__speed ${speed === sp ? 'dvr__speed--on' : ''}`}
              onClick={() => setSpeed(sp)}
            >
              {sp}×
            </button>
          ))}
        </div>

        <button type="button" className={`dvr__live ${atLive ? 'dvr__live--on' : ''}`} onClick={goLive}>
          ● LIVE
        </button>

        <span className="dvr__spacer" />

        <label className="dvr__field">
          <span>From</span>
          <input
            type="datetime-local"
            value={isoToLocal(from)}
            min={range ? isoToLocal(range.earliest) : undefined}
            max={range ? isoToLocal(range.latest) : undefined}
            onChange={(e) => setFrom(localToIso(e.target.value) ?? from)}
          />
        </label>
        <label className="dvr__field">
          <span>To</span>
          <input
            type="datetime-local"
            value={isoToLocal(to)}
            min={range ? isoToLocal(range.earliest) : undefined}
            max={range ? isoToLocal(range.latest) : undefined}
            onChange={(e) => setTo(localToIso(e.target.value) ?? to)}
          />
        </label>
        <label className="dvr__field">
          <span>UID</span>
          <input type="text" value={uid} onChange={(e) => setUid(e.target.value)} placeholder="all" />
        </label>
        <button type="button" className="btn btn--sm" onClick={loadWindow} disabled={loading || !from || !to}>
          {loading ? 'Loading…' : loaded ? 'Apply' : 'Load'}
        </button>
        <button type="button" className="dvr__close" onClick={close} aria-label="Close timeline" title="Close">
          ✕
        </button>
      </div>

      <div
        className="dvr__track"
        ref={trackRef}
        style={{ height: TRACK_H }}
        onPointerDown={onTrackPointerDown}
        onPointerMove={onTrackPointerMove}
        onPointerUp={onTrackPointerUp}
        onPointerLeave={() => setHover(null)}
      >
        <canvas className="dvr__canvas" ref={canvasRef} style={{ width: '100%', height: TRACK_H }} />
        {ticks.map((tk) => (
          <span className="dvr__tick" key={tk.left} style={{ left: tk.left }}>
            <span className="dvr__tick-label">{hhmmss(new Date(tk.t).toISOString())}</span>
          </span>
        ))}
        {hover != null && !draggingRef.current && (
          <div className="dvr__hover" style={{ left: pct(hover) }}>
            <span className="dvr__hover-label">{hhmmss(new Date(hover).toISOString())}</span>
          </div>
        )}
        {loaded && (
          <div className="dvr__playhead" style={{ left: pct(playhead) }}>
            <span className="dvr__playhead-grab" />
          </div>
        )}
        {!loaded && (
          <div className="dvr__empty">
            {range ? 'Load a window to scrub.' : 'No history available yet.'}
          </div>
        )}
      </div>
    </section>
  );
}
