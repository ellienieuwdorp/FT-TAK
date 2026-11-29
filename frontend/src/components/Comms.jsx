// Bottom comms panel: CHAT / MAP tabs with EVERYONE / NOTES sub-channels.
//
// The EVERYONE channel is live GeoChat: history comes from GET /api/chat
// (newest last, owned by App and passed down), the composer posts to
// POST /api/chat, and the server fans the message out to all TAK clients.
// After a successful send we call onSent so App refetches the history.

import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import MyDeviceChannels from './MyDeviceChannels.jsx';
import { sendChat, getNotes, createNote, updateNote, deleteNote, getEvents, getAudit, getMyChannels, setMyChannel } from '../api.js';
import { initial, relativeTime } from '../format.js';
import { cotTypeToSidc, sidcIcon } from '../milsym.js';

// A grab handle on the panel's top edge: drag up to grow, down to shrink. The
// panel is anchored bottom-left, so height is what changes. Persisted per browser.
function useVerticalResize(storageKey, initialHeight) {
  const [height, setHeight] = useState(() => {
    const saved = Number(localStorage.getItem(storageKey));
    return saved >= 160 ? saved : initialHeight;
  });
  const heightRef = useRef(height);
  heightRef.current = height;

  const onGrab = (e) => {
    e.preventDefault();
    const startY = e.clientY;
    const startH = heightRef.current;
    const onMove = (ev) => {
      const next = Math.min(Math.max(startH + (startY - ev.clientY), 160), window.innerHeight - 110);
      setHeight(next);
    };
    const onUp = () => {
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', onUp);
      localStorage.setItem(storageKey, String(Math.round(heightRef.current)));
    };
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', onUp);
  };

  useEffect(() => {
    const clamp = () => setHeight((h) => Math.min(h, window.innerHeight - 110));
    window.addEventListener('resize', clamp);
    return () => window.removeEventListener('resize', clamp);
  }, []);

  return [height, onGrab];
}

// Debounced whole-log search for a feed tab. Empty query → results is null and
// the caller renders the live-fed prop list as before; non-empty → the server
// searches its whole retained ring and we render that snapshot instead
// (live-append is effectively paused until the query is cleared).
function useFeedSearch(fetcher) {
  const [query, setQuery] = useState('');
  const [results, setResults] = useState(null);
  const q = query.trim();
  useEffect(() => {
    if (!q) {
      setResults(null);
      return undefined;
    }
    let alive = true;
    setResults(null); // retyping drops the previous snapshot while fetching
    const t = setTimeout(async () => {
      // 1000 covers the server's whole retained ring (Recent clamps to Cap);
      // null (fetch failure) still resolves so the hint can't spin forever.
      const r = await fetcher(1000, q);
      if (alive) setResults(r ?? []);
    }, 350);
    return () => {
      alive = false;
      clearTimeout(t);
    };
  }, [q, fetcher]);
  return { query, setQuery, active: q !== '', results: q ? results : null };
}

// The search box atop the COT EVENTS / AUDIT scroll areas. Escape clears.
function FeedSearch({ search, placeholder }) {
  return (
    <div style={{ padding: '6px 8px 2px' }}>
      <input
        className="field__input"
        type="search"
        placeholder={placeholder}
        value={search.query}
        onChange={(e) => search.setQuery(e.target.value)}
        onKeyDown={(e) => {
          if (e.key === 'Escape') search.setQuery('');
        }}
        style={{ width: '100%' }}
      />
      {search.active && (
        <div style={{ padding: '4px 2px 0', fontSize: 10, letterSpacing: '.4px', color: 'var(--ink-muted)' }}>
          {search.results == null
            ? 'searching whole log…'
            : `${search.results.length}${search.results.length >= 1000 ? '+' : ''} match${search.results.length === 1 ? '' : 'es'} in the whole log · Esc clears`}
        </div>
      )}
    </div>
  );
}

// Coordinates inside chat text ("52.3779, 11.8214" or "lat 52.37, lon 11.82"
// — the shapes the Claude assistant and geocode answers use) become fly-to
// buttons. Decimal pairs only, range-validated, so versions/ids don't match.
const COORD_RE = /(?:lat\s+)?(-?\d{1,2}\.\d{2,7})°?\s*,\s*(?:lon\s+)?(-?\d{1,3}\.\d{2,7})°?/gi;

// @mentions — an "@" at a word boundary followed by a name (@claude, @alpha,
// @TRACKER-1). Highlighted so you can see at a glance that a message is aimed
// at someone. The boundary group keeps email-like "foo@bar" from matching.
const MENTION_RE = /(^|[^\w@])(@[A-Za-z0-9][A-Za-z0-9_.-]*)/g;

// Split a plain string, wrapping @mentions in a highlight. Returns an array of
// strings and <mark> nodes (empty array for empty input).
function splitMentions(text, nextKey) {
  if (!text) return [];
  const nodes = [];
  MENTION_RE.lastIndex = 0;
  let last = 0;
  let m;
  while ((m = MENTION_RE.exec(text)) !== null) {
    const start = m.index + m[1].length; // position of the "@"
    if (start > last) nodes.push(text.slice(last, start));
    nodes.push(
      <mark key={`mn${nextKey()}`} className="chat-msg__mention">{m[2]}</mark>,
    );
    last = start + m[2].length;
  }
  if (last < text.length) nodes.push(text.slice(last));
  return nodes;
}

// Render chat text: coordinate pairs become fly-to buttons (when onGoTo is
// available), @mentions are highlighted, everything else is plain text.
function renderChatText(text, onGoTo) {
  if (typeof text !== 'string') return text;
  const nodes = [];
  let keyi = 0;
  const nextKey = () => keyi++;
  const pushPlain = (s) => { for (const part of splitMentions(s, nextKey)) nodes.push(part); };

  if (!onGoTo) {
    pushPlain(text);
    return nodes.length ? nodes : text;
  }

  COORD_RE.lastIndex = 0;
  let last = 0;
  let m;
  while ((m = COORD_RE.exec(text)) !== null) {
    const lat = Number(m[1]);
    const lon = Number(m[2]);
    if (Math.abs(lat) > 90 || Math.abs(lon) > 180) continue;
    pushPlain(text.slice(last, m.index));
    nodes.push(
      <button
        key={`co${nextKey()}`}
        type="button"
        className="chat-msg__coord"
        title="Go to on map"
        onClick={() => onGoTo({ lat, lon })}
      >
        ◎ {text.slice(m.index, COORD_RE.lastIndex)}
      </button>,
    );
    last = COORD_RE.lastIndex;
  }
  pushPlain(text.slice(last));
  return nodes.length ? nodes : text;
}

function ChatMessage({ c, onGoTo }) {
  const who = c.senderCallsign || c.senderUid || 'UNKNOWN';
  return (
    <div className="chat-msg">
      <span className="chat-msg__avatar">{initial(who)}</span>
      <div className="chat-msg__body">
        <div className="chat-msg__head">
          <span className="chat-msg__who">{who}</span>
          {c.room && c.room !== 'All Chat Rooms' && (
            <span className="chat-msg__dm" title={`Direct message · ${c.room}`}>→ {c.room}</span>
          )}
          <span className="chat-msg__time">{relativeTime(c.sentAt)}</span>
        </div>
        <div className="chat-msg__text">{renderChatText(c.text, onGoTo)}</div>
      </div>
    </div>
  );
}

// A single COT EVENTS / AUDIT row. onClick (geo events: fly the map there),
// onContextMenu (event actions menu) and actions (the ⌖ go-to button) are all
// optional — AUDIT rows pass none of them.
function FeedRow({ icon, severity, title, detail, meta, onClick, onContextMenu, actions }) {
  return (
    <div
      className={`feed-row feed-row--${severity || 'info'}`}
      onClick={onClick}
      onContextMenu={onContextMenu}
      style={onClick ? { cursor: 'pointer' } : undefined}
      title={
        onContextMenu
          ? onClick
            ? 'Click to go to on the map · right-click: ask Claude'
            : 'Right-click: ask Claude about this event'
          : undefined
      }
    >
      <span className="feed-row__icon" aria-hidden>{icon}</span>
      <div className="feed-row__body">
        <div className="feed-row__title">{title}</div>
        {detail && <div className="feed-row__detail">{detail}</div>}
      </div>
      {actions}
      <span className="feed-row__time">{meta}</span>
    </div>
  );
}

// CHANNELS tab: tune in/out of your own channels. Lists the caller's effective
// grants (direct ∪ group — the same set the device channel selector sees); the
// IN / OUT toggles write the WEB view's own per-device mute overlay (shared by
// every browser tab/session of this account). Devices tune independently via
// ATAK's channel selector — a toggle here never silences them, and a
// device-side deselect never dims the web map. Loaded when the tab opens,
// refreshed after each toggle — no polling.
function ChannelsTab() {
  const [data, setData] = useState(null);
  const [busy, setBusy] = useState(null); // channel name while a toggle is in flight
  const [error, setError] = useState(null);

  const load = async () => {
    const d = await getMyChannels();
    if (d) setData(d);
  };

  useEffect(() => {
    load();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const toggle = async (c, dir, next) => {
    setBusy(c.channel);
    setError(null);
    const res = await setMyChannel(c.channel, dir === 'in' ? { in: next } : { out: next });
    if (!res.ok) setError(res.body?.error || 'Toggle failed — check the link and try again.');
    await load(); // light refresh either way: show what the server actually holds
    setBusy(null);
  };

  const chip = (text) => (
    <span
      style={{
        fontSize: 9,
        letterSpacing: '.5px',
        textTransform: 'uppercase',
        border: '1px solid var(--line, rgba(128,128,128,.35))',
        borderRadius: 999,
        padding: '1px 7px',
        color: 'var(--ink-muted)',
        whiteSpace: 'nowrap',
      }}
    >
      {text}
    </span>
  );

  return (
    <div className="comms__body comms__body--feed">
      {error && (
        <div className="comms__send-error" style={{ display: 'block', padding: '6px 10px' }}>{error}</div>
      )}
      {data == null ? (
        <div className="comms__empty">
          <div className="comms__empty-title">Channels</div>
          Loading your channels…
        </div>
      ) : (
        <>
          {(data.channels ?? []).map((c) => {
            const isAnon = c.channel === '__ANON__';
            const tunedIn = c.canIn && !c.mutedIn;
            const tunedOut = c.canOut && !c.mutedOut;
            const rowBusy = busy === c.channel;
            return (
              <div
                key={c.channel}
                className="feed-row feed-row--info"
                style={{ alignItems: 'center', opacity: rowBusy ? 0.55 : 1 }}
              >
                <span className="feed-row__icon" aria-hidden>{isAnon ? '◎' : '#'}</span>
                <div className="feed-row__body">
                  <div className="feed-row__title" style={{ fontFamily: 'var(--font-mono, monospace)' }}>
                    {c.channel}
                  </div>
                  <div className="feed-row__detail">
                    {isAnon
                      ? 'default broadcast lane — always on'
                      : c.mutedIn
                        ? 'muted — not receiving'
                        : tunedOut
                          ? 'tuned in'
                          : 'not sending'}
                  </div>
                </div>
                {chip(isAnon ? 'default' : c.source)}
                {!isAnon && (
                  <span style={{ display: 'flex', gap: 6, marginLeft: 8 }}>
                    <button
                      type="button"
                      className={`toggle-btn ${tunedIn ? 'toggle-btn--on' : 'toggle-btn--off'}`}
                      disabled={rowBusy || !c.canIn}
                      title={
                        !c.canIn
                          ? 'No receive grant on this channel'
                          : tunedIn
                            ? 'Receiving — click to tune out'
                            : 'Muted — click to tune back in'
                      }
                      onClick={() => toggle(c, 'in', !tunedIn)}
                    >
                      IN
                    </button>
                    <button
                      type="button"
                      className={`toggle-btn ${tunedOut ? 'toggle-btn--on' : 'toggle-btn--off'}`}
                      disabled={rowBusy || !c.canOut}
                      title={
                        !c.canOut
                          ? 'No send grant on this channel'
                          : tunedOut
                            ? 'Sending — click to stop sending'
                            : 'Not sending — click to resume'
                      }
                      onClick={() => toggle(c, 'out', !tunedOut)}
                    >
                      OUT
                    </button>
                  </span>
                )}
              </div>
            );
          })}
          <div style={{ padding: '6px 10px', fontSize: 10, letterSpacing: '.3px', color: 'var(--ink-muted)' }}>
            Tuning out mutes the channel for the web view only (all your browser
            sessions) — your devices keep their own tuning in ATAK&apos;s channel list.
            {data.anonFallback &&
              ' A direction with no channel grants rides the default broadcast lane (__ANON__).'}
          </div>

          {/* Per-DEVICE dispatch: tune the actual EUDs you own in/out of
              channels (vs the web-only mute above). */}
          <div className="mydev__head-row">My Devices · dispatch to EUD</div>
          <MyDeviceChannels />
          <div style={{ padding: '4px 10px 8px', fontSize: 10, letterSpacing: '.3px', color: 'var(--ink-muted)' }}>
            These toggles command the physical device in/out of a channel (what it
            actually receives/sends), not just this browser.
          </div>
        </>
      )}
    </div>
  );
}

const EVENT_ICON = {
  'geofence-enter': '⬡',
  'geofence-exit': '⬡',
  delete: '␡',
  mission: '◆',
  alert: '⚠',
};

// A deleted object's own MIL-STD-2525 symbol (same rendering as the map/roster)
// beats the generic delete glyph when we know its CoT type; falls back for
// shapes, feeds and other non-atom types the symbology can't draw.
function eventIcon(e) {
  if (e.kind === 'delete' && e.cotType) {
    const icon = sidcIcon(cotTypeToSidc(e.cotType));
    if (icon) {
      return <img className="feed-row__icon-sym" src={icon.url} alt="" draggable={false} />;
    }
  }
  return EVENT_ICON[e.kind] ?? '•';
}

const TABS = ['chat', 'events', 'audit', 'channels'];

export default function Comms({ chat, cotEvents, audit, onSent, members, chatTarget, onGoTo }) {
  const [tab, setTab] = useState(() => {
    const stored = localStorage.getItem('fttak.comms.tab');
    return TABS.includes(stored) ? stored : 'chat';
  });
  useEffect(() => {
    try {
      localStorage.setItem('fttak.comms.tab', tab);
    } catch {
      /* storage disabled */
    }
  }, [tab]);
  const [sub, setSub] = useState('everyone');
  const [height, onGrab] = useVerticalResize('fttak.comms.height', 268);
  // Minimised to a compact pill; remembered across refresh like the drawer.
  const [minimized, setMinimized] = useState(() => localStorage.getItem('fttak.comms.min') === '1');
  const toggleMin = (v) => {
    setMinimized(v);
    try {
      localStorage.setItem('fttak.comms.min', v ? '1' : '0');
    } catch {
      /* storage disabled */
    }
  };
  const [draft, setDraft] = useState('');
  const [sending, setSending] = useState(false);
  const [sendError, setSendError] = useState(null);
  const [mention, setMention] = useState(null); // @-complete: { start, items, active } | null
  const bodyRef = useRef(null);
  const messages = chat ?? [];

  // Shared notes: loaded when the Notes channel is open, refreshed on a slow
  // poll so other operators' notes appear without a reload.
  const [notes, setNotes] = useState(null);
  const [editingNote, setEditingNote] = useState(null); // { id, text }

  const loadNotes = async () => {
    const n = await getNotes();
    if (n) setNotes(n);
  };

  useEffect(() => {
    if (tab !== 'chat' || sub !== 'notes' || minimized) return undefined;
    loadNotes();
    const timer = setInterval(loadNotes, 20000);
    return () => clearInterval(timer);
  }, [tab, sub, minimized]);

  // Keep the newest message in view: the API returns newest last, so pin the
  // scroll to the bottom whenever traffic arrives on the visible channel.
  useEffect(() => {
    if (tab !== 'chat') return;
    const el = bodyRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, [messages.length, notes?.length, tab, sub]);

  // DM recipient: '' = everyone, else the connected member's uid.
  const [toUid, setToUid] = useState('');

  // Roster "Chat" action: open the panel with that member preselected.
  useEffect(() => {
    if (!chatTarget?.uid) return;
    setToUid(chatTarget.uid);
    setTab('chat');
    toggleMin(false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [chatTarget?.ts]);
  const recipients = (members ?? []).filter((m) => String(m.callsign ?? '').trim());
  const recipient = recipients.find((m) => m.uid === toUid) ?? null;

  const send = async (e) => {
    e.preventDefault();
    const text = draft.trim();
    if (!text || sending) return;
    setSending(true);
    setSendError(null);
    const res = sub === 'notes'
      ? await createNote(text)
      : await sendChat(text, recipient?.callsign ?? null, recipient?.uid ?? null);
    setSending(false);
    if (res.ok) {
      setDraft('');
      if (sub === 'notes') loadNotes();
      else if (onSent) onSent();
    } else {
      setSendError(res.body?.error || 'Send failed — check the link and try again.');
    }
  };

  const saveNoteEdit = async () => {
    const text = editingNote?.text?.trim();
    if (!text) return;
    const res = await updateNote(editingNote.id, text);
    if (res.ok) {
      setEditingNote(null);
      loadNotes();
    } else {
      setSendError(res.body?.error || 'Edit failed.');
    }
  };

  const removeNote = async (n) => {
    // eslint-disable-next-line no-alert
    if (!window.confirm('Delete this note for everyone?')) return;
    const res = await deleteNote(n.id);
    if (res.ok) loadNotes();
    else setSendError(res.body?.error || 'Delete failed.');
  };

  const events = cotEvents ?? [];
  const audits = audit ?? [];

  // "Clear" empties the visible COT EVENTS list client-side only — the server
  // log is untouched and new events still appear.
  const [clearedIds, setClearedIds] = useState(() => new Set());
  const visibleEvents = events.filter((e) => !clearedIds.has(e.id));
  const clearEvents = () =>
    setClearedIds((prev) => new Set([...prev, ...events.map((e) => e.id)]));

  // Whole-log search overlays: the live prop lists stay untouched; a non-empty
  // query swaps in a server-side search snapshot instead.
  const eventSearch = useFeedSearch(getEvents);
  const auditSearch = useFeedSearch(getAudit);
  const shownEvents = eventSearch.active ? eventSearch.results ?? [] : visibleEvents;
  const shownAudits = auditSearch.active ? auditSearch.results ?? [] : audits;

  // Prefer the originating entity's CURRENT position over the event's
  // time-of-occurrence snapshot — by the time someone clicks Go To, a moving
  // target may be well past where it was when the event fired. Falls back to
  // the snapshot for events with no live uid match (offline device, or an
  // event with no originating entity at all).
  const eventTarget = (ev) => {
    const live = ev?.uid ? (members ?? []).find((m) => m.uid === ev.uid) : null;
    const liveLat = live?.lastPoint?.lat ?? live?.lat;
    const liveLon = live?.lastPoint?.lon ?? live?.lon;
    if (Number.isFinite(liveLat) && Number.isFinite(liveLon)) return { lat: liveLat, lon: liveLon };
    return Number.isFinite(ev?.lat) && Number.isFinite(ev?.lon) ? { lat: ev.lat, lon: ev.lon } : null;
  };

  // Right-click menu on an event row ("Ask Claude", go-to). Same dismissal
  // pattern as the roster's member menu: click-away / Escape.
  const [eventMenu, setEventMenu] = useState(null); // { e, x, y } | null
  const openEventMenu = (e, clickEv) => {
    clickEv.preventDefault();
    setEventMenu({ e, x: clickEv.clientX, y: clickEv.clientY });
  };

  useEffect(() => {
    if (!eventMenu) return undefined;
    // Ignore events in the same tick as the opening right-click.
    const openedAt = Date.now();
    const maybeClose = (ev) => {
      if (Date.now() - openedAt < 50) return;
      if (!ev.target.closest?.('.member-menu')) setEventMenu(null);
    };
    const onKey = (ev) => {
      if (ev.key === 'Escape') setEventMenu(null);
    };
    window.addEventListener('pointerdown', maybeClose, true);
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('pointerdown', maybeClose, true);
      window.removeEventListener('keydown', onKey);
    };
  }, [eventMenu]);

  // "Ask Claude" (event context menu) pre-fills the chat composer with an
  // @claude prompt about the event, then focuses it with the cursor at the
  // end — the tick state defers the focus until the chat tab has rendered.
  const composerRef = useRef(null);
  const [focusTick, setFocusTick] = useState(0);
  useEffect(() => {
    if (!focusTick) return;
    const el = composerRef.current;
    if (el) {
      el.focus();
      el.setSelectionRange(el.value.length, el.value.length);
    }
  }, [focusTick]);

  // @-mention autocomplete. Candidates: the assistant ("Claude") plus every
  // connected callsign. Type "@", Tab/Enter completes the highlighted name.
  const mentionNames = (() => {
    const out = ['Claude'];
    const seen = new Set(['claude']);
    for (const m of recipients) {
      const cs = String(m.callsign ?? '').trim();
      const k = cs.toLowerCase();
      if (cs && !seen.has(k)) { seen.add(k); out.push(cs); }
    }
    return out;
  })();

  // The "@word" being typed at the caret → a candidate list, or null.
  const refreshMention = (value, caret) => {
    const c = caret ?? value.length;
    const m = value.slice(0, c).match(/(?:^|\s)@([\w.-]*)$/);
    if (!m) { setMention(null); return; }
    const q = m[1].toLowerCase();
    const items = mentionNames.filter((n) => n.toLowerCase().startsWith(q)).slice(0, 6);
    setMention(items.length ? { start: c - m[1].length - 1, items, active: 0 } : null);
  };

  const completeMention = (name) => {
    const el = composerRef.current;
    const caret = el?.selectionStart ?? draft.length;
    const start = mention?.start ?? caret;
    const before = draft.slice(0, start);
    const insert = `@${name} `;
    setDraft(before + insert + draft.slice(caret));
    setMention(null);
    requestAnimationFrame(() => {
      const pos = before.length + insert.length;
      if (el) { el.focus(); el.setSelectionRange(pos, pos); }
    });
  };

  const mentionKeyDown = (e) => {
    if (!mention || mention.items.length === 0) return;
    if (e.key === 'Tab' || e.key === 'Enter') {
      e.preventDefault();
      completeMention(mention.items[mention.active]);
    } else if (e.key === 'ArrowDown') {
      e.preventDefault();
      setMention((x) => x && { ...x, active: (x.active + 1) % x.items.length });
    } else if (e.key === 'ArrowUp') {
      e.preventDefault();
      setMention((x) => x && { ...x, active: (x.active - 1 + x.items.length) % x.items.length });
    } else if (e.key === 'Escape') {
      setMention(null);
    }
  };

  const replyToEvent = (ev) => {
    const where =
      Number.isFinite(ev.lat) && Number.isFinite(ev.lon)
        ? ` at ${ev.lat.toFixed(5)}, ${ev.lon.toFixed(5)}`
        : '';
    setDraft(`@claude ${ev.title}${ev.detail ? ` (${ev.detail})` : ''}${where} — `);
    setSendError(null);
    setTab('chat');
    setSub('everyone');
    setToUid('');
    toggleMin(false);
    setFocusTick((t) => t + 1);
  };

  if (minimized) {
    const alertCount = events.filter((e) => e.severity === 'critical' || e.severity === 'warn').length;
    return (
      <section className="comms comms--min">
        <button type="button" className="comms__restore" onClick={() => toggleMin(false)} title="Open comms">
          💬 Comms
          {messages.length > 0 && <span className="comms__restore-count">{messages.length}</span>}
          {alertCount > 0 && <span className="comms__restore-count comms__restore-count--alert">{alertCount}</span>}
          <span aria-hidden>▴</span>
        </button>
      </section>
    );
  }

  return (
    <section className="comms" style={{ height }}>
      <div className="comms__resize" onMouseDown={onGrab} title="Drag to resize" />
      <div className="comms__tabs">
        <button
          type="button"
          className={`comms__tab ${tab === 'chat' ? 'comms__tab--active' : ''}`}
          onClick={() => setTab('chat')}
        >
          Chat
        </button>
        <button
          type="button"
          className={`comms__tab ${tab === 'events' ? 'comms__tab--active' : ''}`}
          onClick={() => setTab('events')}
        >
          CoT Events
          {visibleEvents.length > 0 && <span className="comms__tab-count">{visibleEvents.length}</span>}
        </button>
        <button
          type="button"
          className={`comms__tab ${tab === 'audit' ? 'comms__tab--active' : ''}`}
          onClick={() => setTab('audit')}
        >
          Audit
        </button>
        <button
          type="button"
          className={`comms__tab ${tab === 'channels' ? 'comms__tab--active' : ''}`}
          onClick={() => setTab('channels')}
          title="Tune the web view in/out of your channels — devices keep their own tuning"
        >
          Channels
        </button>
        <span className="comms__spacer" />
        <button
          type="button"
          className="comms__min-btn"
          onClick={() => toggleMin(true)}
          title="Minimise chat"
          aria-label="Minimise chat"
        >
          ▾
        </button>
      </div>

      {tab === 'chat' && (
        <div className="comms__subtabs">
          <button
            type="button"
            className={`comms__subtab ${sub === 'everyone' ? 'comms__subtab--active' : ''}`}
            onClick={() => setSub('everyone')}
          >
            Everyone
          </button>
          <button
            type="button"
            className={`comms__subtab ${sub === 'notes' ? 'comms__subtab--active' : ''}`}
            onClick={() => setSub('notes')}
          >
            Notes
          </button>
        </div>
      )}

      {tab === 'events' && (
        <div className="comms__body comms__body--feed">
          <FeedSearch search={eventSearch} placeholder="Search the whole event log…" />
          {!eventSearch.active && visibleEvents.length > 0 && (
            <div style={{ display: 'flex', justifyContent: 'flex-end', padding: '2px 6px' }}>
              <button
                type="button"
                className="btn btn--ghost btn--sm"
                onClick={clearEvents}
                title="Clear the visible list (view only — new events still appear)"
              >
                Clear
              </button>
            </div>
          )}
          {shownEvents.length === 0 ? (
            // While a search is in flight the hint above already says so.
            (!eventSearch.active || eventSearch.results != null) && (
              <div className="comms__empty">
                {eventSearch.active ? (
                  <div className="comms__empty-title">No matching events</div>
                ) : (
                  <>
                    <div className="comms__empty-title">No events</div>
                    Geofence crossings, object deletions, mission changes and emergencies appear here as they happen.
                  </>
                )}
              </div>
            )
          ) : (
            shownEvents.map((e) => {
              const target = eventTarget(e);
              return (
              <FeedRow
                key={e.id}
                icon={eventIcon(e)}
                severity={e.severity}
                title={e.title}
                detail={e.detail}
                meta={relativeTime(e.at)}
                onClick={
                  onGoTo && target
                    ? () => onGoTo(target)
                    : undefined
                }
                onContextMenu={(clickEv) => openEventMenu(e, clickEv)}
                actions={
                  // ⌖ flies the map to the event's originating entity (its
                  // CURRENT position when tracked live, else the event-time
                  // snapshot) — stays on this tab; hidden when neither is known.
                  onGoTo && target ? (
                    <button
                      type="button"
                      className="btn btn--ghost btn--sm"
                      title="Go to on map"
                      aria-label="Go to this event on the map"
                      onClick={(clickEv) => {
                        clickEv.stopPropagation();
                        onGoTo(target);
                      }}
                    >
                      ⌖
                    </button>
                  ) : undefined
                }
              />
              );
            })
          )}
        </div>
      )}

      {tab === 'audit' && (
        <div className="comms__body comms__body--feed">
          <FeedSearch search={auditSearch} placeholder="Search the whole audit log…" />
          {shownAudits.length === 0 ? (
            (!auditSearch.active || auditSearch.results != null) && (
              <div className="comms__empty">
                {auditSearch.active ? (
                  <div className="comms__empty-title">No matching audit entries</div>
                ) : (
                  <>
                    <div className="comms__empty-title">No audit entries</div>
                    Administrative actions — user, plugin, mission, channel, certificate and settings changes — are logged here.
                  </>
                )}
              </div>
            )
          ) : (
            shownAudits.map((a) => (
              <FeedRow
                key={a.id}
                icon="❏"
                severity="info"
                title={`${a.actor} · ${a.action}`}
                detail={`${a.target ?? ''}${a.detail ? ` — ${a.detail}` : ''}${a.ip ? ` · ip ${a.ip}` : ''}${a.client && a.client !== 'web' ? ` · ${a.client}` : ''}`}
                meta={relativeTime(a.at)}
              />
            ))
          )}
        </div>
      )}

      {tab === 'channels' && <ChannelsTab />}

      {tab === 'chat' && (
      <div className="comms__body" ref={bodyRef}>
        {sub === 'notes' ? (
          notes == null ? (
            <div className="comms__empty">
              <div className="comms__empty-title">Notes</div>
              Loading shared notes…
            </div>
          ) : notes.length === 0 ? (
            <div className="comms__empty">
              <div className="comms__empty-title">No notes yet</div>
              Shared notes are visible to every operator. Write the first one below.
            </div>
          ) : (
            notes.map((n) => (
              <div className="chat-msg" key={n.id}>
                <span className="chat-msg__avatar">{initial(n.author)}</span>
                <div className="chat-msg__body">
                  <div className="chat-msg__head">
                    <span className="chat-msg__who">{n.author}</span>
                    <span className="chat-msg__time">
                      {relativeTime(n.createdAt)}
                      {n.updatedAt ? ' · edited' : ''}
                    </span>
                    <span style={{ marginLeft: 'auto', display: 'flex', gap: 6 }}>
                      {editingNote?.id === n.id ? (
                        <>
                          <button type="button" className="btn btn--ghost btn--sm" onClick={saveNoteEdit}>
                            Save
                          </button>
                          <button
                            type="button"
                            className="btn btn--ghost btn--sm"
                            onClick={() => setEditingNote(null)}
                          >
                            Cancel
                          </button>
                        </>
                      ) : (
                        <>
                          <button
                            type="button"
                            className="btn btn--ghost btn--sm"
                            onClick={() => setEditingNote({ id: n.id, text: n.text })}
                          >
                            Edit
                          </button>
                          <button type="button" className="btn btn--ghost btn--sm" onClick={() => removeNote(n)}>
                            Delete
                          </button>
                        </>
                      )}
                    </span>
                  </div>
                  {editingNote?.id === n.id ? (
                    <textarea
                      className="field__input"
                      rows={3}
                      value={editingNote.text}
                      onChange={(e) => setEditingNote({ ...editingNote, text: e.target.value })}
                      style={{ width: '100%', marginTop: 4 }}
                    />
                  ) : (
                    <div className="chat-msg__text" style={{ whiteSpace: 'pre-wrap' }}>{renderChatText(n.text, onGoTo)}</div>
                  )}
                </div>
              </div>
            ))
          )
        ) : (
          <>
            <div className="comms__pinned">
              <span className="comms__pinned-icon">⚑</span>
              <div>
                <div className="comms__pinned-title">Pinned · Net Control</div>
                <div className="comms__pinned-text">
                  GeoChat net is live — messages sent here fan out to every connected
                  TAK client.
                </div>
              </div>
            </div>
            {messages.length === 0 ? (
              <div className="comms__empty">
                <div className="comms__empty-title">No traffic</div>
                No GeoChat traffic yet. Messages from the net will appear here.
              </div>
            ) : (
              messages.map((c, i) => <ChatMessage key={`${c.uid}-${i}`} c={c} onGoTo={onGoTo} />)
            )}
          </>
        )}
      </div>
      )}

      {tab === 'chat' && (
      <form className="comms__composer" onSubmit={send}>
        {mention && mention.items.length > 0 && (
          <ul className="comms__mentions">
            {mention.items.map((n, i) => (
              <li key={n}>
                <button
                  type="button"
                  className={i === mention.active ? 'comms__mention--active' : ''}
                  onMouseDown={(e) => { e.preventDefault(); completeMention(n); }}
                >
                  @{n}
                </button>
              </li>
            ))}
          </ul>
        )}
        {sub !== 'notes' && (
          <select
            className="comms__to"
            value={toUid}
            onChange={(e) => setToUid(e.target.value)}
            title="Send to everyone or directly to one connected client"
            aria-label="Recipient"
          >
            <option value="">To: Everyone</option>
            {recipients.map((m) => (
              <option key={m.uid} value={m.uid}>
                DM: {m.callsign}
              </option>
            ))}
          </select>
        )}
        <input
          ref={composerRef}
          type="text"
          placeholder={
            sub === 'notes'
              ? 'Add a shared note — visible to every operator…'
              : recipient
                ? `Direct message to ${recipient.callsign}…`
                : 'Message to everyone…'
          }
          value={draft}
          onChange={(e) => {
            setDraft(e.target.value);
            setSendError(null);
            refreshMention(e.target.value, e.target.selectionStart);
          }}
          onKeyDown={mentionKeyDown}
          onBlur={() => setMention(null)}
          maxLength={2000}
        />
        <button type="submit" className="btn btn--sm comms__send" disabled={sending || !draft.trim()}>
          {sending ? (sub === 'notes' ? 'Adding' : 'Sending') : sub === 'notes' ? 'Add Note' : 'Send'}
        </button>
        {sendError && <span className="comms__send-error">{sendError}</span>}
      </form>
      )}

      {eventMenu && createPortal(
        <div
          className="member-menu"
          style={{
            left: Math.min(eventMenu.x, window.innerWidth - 240),
            top: Math.min(eventMenu.y, window.innerHeight - 130),
          }}
        >
          <div className="member-menu__head">{eventMenu.e.title}</div>
          {onGoTo && eventTarget(eventMenu.e) && (
            <button
              type="button"
              className="member-menu__item"
              onClick={() => {
                onGoTo(eventTarget(eventMenu.e));
                setEventMenu(null);
              }}
            >
              ⌖ Go to on map
            </button>
          )}
          <button
            type="button"
            className="member-menu__item"
            title="Ask Claude about this event — pre-fills the chat composer"
            onClick={() => {
              replyToEvent(eventMenu.e);
              setEventMenu(null);
            }}
          >
            💬 Ask Claude about this event
          </button>
        </div>,
        document.body,
      )}
    </section>
  );
}
