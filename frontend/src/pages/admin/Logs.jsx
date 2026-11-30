// Logs: live tail of the server's in-memory log ring buffer (admin-only).
//   GET /api/logs?after=<seq>&limit=<n>   → { entries, lastSeq }
// Polls every 2s with the lastSeq cursor so only new entries travel; all
// levels are buffered client-side (cap ~3000) and filtered locally so the
// level/text filters apply instantly to what's already on screen.

import { useEffect, useMemo, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import { getLogs, getAudit } from '../../api.js';
import { dateTime } from '../../format.js';

const LEVELS = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'];
const LEVEL_RANK = Object.fromEntries(LEVELS.map((l, i) => [l, i]));
const MAX_ROWS = 3000;
const PAGE = 500;

// Filter persistence (mirrors frontend/src/settings.js): the min-level and
// text filters survive a refresh under fttak.logs.*; Pause/Clear stay
// session-only.
const LEVEL_KEY = 'fttak.logs.level';
const Q_KEY = 'fttak.logs.q';
const TAB_KEY = 'fttak.logs.tab';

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

  // Audit tab: the persisted admin AUDIT feed (who did what), searched
  // SERVER-SIDE via /api/audit?q= — unlike the in-memory log tail above, this
  // reaches the backend's retained ring so a search covers history, not just
  // what the browser has buffered.
  const [tab, setTab] = useState(() => (readStored(TAB_KEY, 'stream') === 'audit' ? 'audit' : 'stream'));
  const [auditRows, setAuditRows] = useState(null); // null = not loaded yet
  const [auditQ, setAuditQ] = useState('');
  const [auditErr, setAuditErr] = useState(false);
  const [auditLoading, setAuditLoading] = useState(false);
  const [auditNonce, setAuditNonce] = useState(0); // manual Refresh trigger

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

  // Fetch audit records when the tab is open: on first open, on a (debounced)
  // search change, and on manual Refresh. Empty query → the recent page;
  // otherwise the backend searches its whole retained ring and returns matches.
  useEffect(() => {
    if (tab !== 'audit') return undefined;
    let alive = true;
    setAuditLoading(true);
    const needle = auditQ.trim();
    const t = setTimeout(async () => {
      const r = await getAudit(500, needle || undefined);
      if (!alive) return;
      setAuditLoading(false);
      if (r == null) {
        setAuditErr(true);
        setAuditRows((prev) => prev ?? []);
      } else {
        setAuditErr(false);
        setAuditRows(r);
      }
    }, needle ? 350 : 0);
    return () => {
      alive = false;
      clearTimeout(t);
    };
  }, [tab, auditQ, auditNonce]);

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
        <div className="page-head__sub">
          {tab === 'audit'
            ? 'Audit log — who did what, searched server-side'
            : 'Live server log tail — in-memory ring buffer'}
        </div>
      </div>

      <div style={{ display: 'flex', gap: 6, marginBottom: 12 }}>
        {[['stream', 'Live stream'], ['audit', 'Audit']].map(([key, label]) => (
          <button
            key={key}
            type="button"
            className={`btn btn--sm ${tab === key ? '' : 'btn--ghost'}`}
            onClick={() => {
              setTab(key);
              writeStored(TAB_KEY, key);
            }}
          >
            {label}
          </button>
        ))}
      </div>

      {tab === 'stream' && (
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
      )}

      {tab === 'audit' && (
      <Panel title={`Audit · ${(auditRows ?? []).length}${auditLoading ? ' · …' : ''}${auditQ.trim() ? ' · search' : ''}`}>
        <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', marginBottom: 10 }}>
          <input
            className="field__input"
            style={{ flex: 1, minWidth: 220 }}
            placeholder="Search actor, action, target, detail, IP, client…"
            value={auditQ}
            onChange={(e) => setAuditQ(e.target.value)}
          />
          {auditQ && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setAuditQ('')}>
              Clear
            </button>
          )}
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setAuditNonce((n) => n + 1)}>
            Refresh
          </button>
        </div>

        {auditErr && (
          <div style={{ marginBottom: 8 }}>
            <span className="form-feedback form-feedback--error">Audit fetch failed — try Refresh.</span>
          </div>
        )}

        <div
          style={{
            maxHeight: '65vh',
            minHeight: 240,
            overflowY: 'auto',
            border: '1px solid var(--border-panel)',
            borderRadius: 2,
            padding: 8,
          }}
        >
          {auditRows == null ? (
            <div style={{ opacity: 0.6, fontSize: 13, padding: 8 }}>Loading audit records…</div>
          ) : auditRows.length === 0 ? (
            <div style={{ opacity: 0.6, fontSize: 13, padding: 8 }}>
              {auditQ.trim() ? 'No audit records match your search.' : 'No audit records yet.'}
            </div>
          ) : (
            auditRows.map((a) => (
              <div
                key={a.id}
                style={{ display: 'flex', gap: 10, alignItems: 'baseline', padding: '3px 0' }}
              >
                <span className="data-table__mono" style={{ opacity: 0.55, flexShrink: 0 }} title={a.at}>
                  {dateTime(a.at)}
                </span>
                <span className="chip chip--brand" style={{ flexShrink: 0 }}>
                  {a.actor || 'system'}
                </span>
                <span className="data-table__mono" style={{ flexShrink: 0, fontWeight: 600 }}>
                  {a.action}
                </span>
                <span style={{ flex: 1, wordBreak: 'break-word' }}>
                  <span className="data-table__mono">{a.target}</span>
                  {a.detail ? <span style={{ opacity: 0.7 }}> — {a.detail}</span> : null}
                  {a.ip ? <span style={{ opacity: 0.5 }}> · ip {a.ip}</span> : null}
                  {a.client && a.client !== 'web' ? <span style={{ opacity: 0.5 }}> · {a.client}</span> : null}
                </span>
              </div>
            ))
          )}
        </div>

        <p className="panel__note" style={{ marginTop: 8 }}>
          Server-side search across the retained audit ring (~1000 most recent actions) — user, channel,
          mission, cert, settings and plugin changes, newest first. Unlike the live tail, this reaches the
          backend so a search covers history the browser never buffered.
        </p>
      </Panel>
      )}
    </>
  );
}
