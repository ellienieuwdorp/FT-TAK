// Logs: live tail of the server's in-memory log ring buffer (admin-only).
//   GET /api/logs?after=<seq>&limit=<n>   → { entries, lastSeq }
// Polls every 2s with the lastSeq cursor so only new entries travel; all
// levels are buffered client-side (cap ~3000) and filtered locally so the
// level/text filters apply instantly to what's already on screen.

import { useEffect, useMemo, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import { getLogs } from '../../api.js';

const LEVELS = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'];
const LEVEL_RANK = Object.fromEntries(LEVELS.map((l, i) => [l, i]));
const MAX_ROWS = 3000;
const PAGE = 500;

// Filter persistence (mirrors frontend/src/settings.js): the min-level and
// text filters survive a refresh under fttak.logs.*; Pause/Clear stay
// session-only.
const LEVEL_KEY = 'fttak.logs.level';
const Q_KEY = 'fttak.logs.q';

function readStored(key, fallback) {
  try {
    const raw = localStorage.getItem(key);
    if (raw == null) return fallback;
    const v = JSON.parse(raw);
    return typeof v === typeof fallback ? v : fallback;
  } catch {
    return fallback;
  }
}

function writeStored(key, value) {
  try {
    localStorage.setItem(key, JSON.stringify(value));
  } catch {
    /* storage unavailable — filters stay session-local */
  }
}

function levelChip(level) {
  const cls =
    level === 'Error' || level === 'Critical'
      ? 'chip chip--fault'
      : level === 'Warning'
        ? 'chip chip--warn'
        : 'chip chip--off';
  const short = level === 'Information' ? 'INFO' : level === 'Warning' ? 'WARN' : level.toUpperCase();
  return (
    <span className={cls} style={{ minWidth: 64, justifyContent: 'center' }}>
      {short}
    </span>
  );
}

function timeOf(ts) {
  const d = new Date(ts);
  return Number.isNaN(d.getTime()) ? String(ts) : d.toLocaleTimeString([], { hour12: false });
}

export default function Logs() {
  const [rows, setRows] = useState([]);
  const [paused, setPaused] = useState(false);
  const [minLevel, setMinLevel] = useState(() => {
    const v = readStored(LEVEL_KEY, 'Information');
    return LEVELS.includes(v) ? v : 'Information';
  });
  const [q, setQ] = useState(() => readStored(Q_KEY, ''));
  const [error, setError] = useState(false);

  const cursorRef = useRef(0); // lastSeq we've consumed
  const scrollRef = useRef(null);
  const atBottomRef = useRef(true);
  const busyRef = useRef(false);

  const poll = async () => {
    if (busyRef.current) return;
    busyRef.current = true;
    try {
      // Drain until caught up — a cold start or a long pause can be several
      // pages behind the ring buffer's head.
      for (let i = 0; i < 8; i++) {
        const res = await getLogs({ after: cursorRef.current, limit: PAGE });
        if (!res) {
          setError(true);
          return;
        }
        setError(false);
        const entries = res.entries || [];
        if (entries.length > 0) {
          cursorRef.current = entries[entries.length - 1].seq;
          setRows((prev) => {
            const next = prev.concat(entries);
            return next.length > MAX_ROWS ? next.slice(next.length - MAX_ROWS) : next;
          });
        } else {
          cursorRef.current = res.lastSeq ?? cursorRef.current;
        }
        if (entries.length < PAGE) break;
      }
    } finally {
      busyRef.current = false;
    }
  };

  useEffect(() => {
    if (paused) return undefined;
    poll();
    const timer = setInterval(poll, 2000);
    return () => clearInterval(timer);
  }, [paused]); // eslint-disable-line react-hooks/exhaustive-deps

  const filtered = useMemo(() => {
    const min = LEVEL_RANK[minLevel] ?? 0;
    const needle = q.trim().toLowerCase();
    return rows.filter((r) => {
      if ((LEVEL_RANK[r.level] ?? 0) < min) return false;
      if (!needle) return true;
      return (
        (r.message || '').toLowerCase().includes(needle) ||
        (r.category || '').toLowerCase().includes(needle)
      );
    });
  }, [rows, minLevel, q]);

  // Stick to the bottom only when the user is already there.
  const onScroll = () => {
    const el = scrollRef.current;
    if (!el) return;
    atBottomRef.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
  };

  useEffect(() => {
    const el = scrollRef.current;
    if (el && atBottomRef.current) el.scrollTop = el.scrollHeight;
  }, [filtered]);

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Logs</h1>
        <div className="page-head__sub">Live server log tail — in-memory ring buffer</div>
      </div>

      <Panel title={`Log stream · ${filtered.length}${paused ? ' · paused' : ''}`}>
        <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', marginBottom: 10 }}>
          <select
            className="field__input"
            style={{ width: 'auto' }}
            value={minLevel}
            onChange={(e) => {
              setMinLevel(e.target.value);
              writeStored(LEVEL_KEY, e.target.value);
            }}
            aria-label="Minimum level"
          >
            {LEVELS.map((l) => (
              <option key={l} value={l}>
                {l === 'Information' ? 'Info' : l} +
              </option>
            ))}
          </select>
          <input
            className="field__input"
            style={{ flex: 1, minWidth: 180 }}
            placeholder="Filter message or category…"
            value={q}
            onChange={(e) => {
              setQ(e.target.value);
              writeStored(Q_KEY, e.target.value);
            }}
          />
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setPaused((p) => !p)}>
            {paused ? 'Resume' : 'Pause'}
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setRows([])}>
            Clear
          </button>
        </div>

        {error && (
          <div style={{ marginBottom: 8 }}>
            <span className="form-feedback form-feedback--error">Log fetch failed — retrying…</span>
          </div>
        )}

        <div
          ref={scrollRef}
          onScroll={onScroll}
          style={{
            maxHeight: '65vh',
            minHeight: 240,
            overflowY: 'auto',
            border: '1px solid var(--border-panel)',
            borderRadius: 2,
            padding: 8,
          }}
        >
          {filtered.length === 0 && (
            <div style={{ opacity: 0.6, fontSize: 13, padding: 8 }}>
              {rows.length === 0 ? 'Waiting for log entries…' : 'Nothing matches the current filter.'}
            </div>
          )}
          {filtered.map((r) => (
            <div
              key={r.seq}
              style={{ display: 'flex', gap: 10, alignItems: 'baseline', padding: '2px 0' }}
            >
              <span className="data-table__mono" style={{ opacity: 0.55, flexShrink: 0 }}>
                {timeOf(r.timestamp)}
              </span>
              {levelChip(r.level)}
              <pre
                className="data-table__mono"
                style={{ margin: 0, whiteSpace: 'pre-wrap', wordBreak: 'break-word', flex: 1 }}
              >
                <span style={{ opacity: 0.55 }}>{r.category}</span> — {r.message}
                {r.exception ? `\n${r.exception}` : ''}
              </pre>
            </div>
          ))}
        </div>

        <p className="panel__note" style={{ marginTop: 8 }}>
          The server keeps the most recent ~2000 events in memory; this view buffers up to {MAX_ROWS} rows
          and polls every 2 seconds while live.
        </p>
      </Panel>
    </>
  );
}
