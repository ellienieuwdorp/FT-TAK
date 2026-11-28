// Bottom comms panel: CHAT / MAP tabs with EVERYONE / NOTES sub-channels.
//
// The EVERYONE channel is live GeoChat: history comes from GET /api/chat
// (newest last, owned by App and passed down), the composer posts to
// POST /api/chat, and the server fans the message out to all TAK clients.
// After a successful send we call onSent so App refetches the history.

import { useEffect, useRef, useState } from 'react';
import { sendChat, getNotes, createNote, updateNote, deleteNote } from '../api.js';
import { initial, relativeTime } from '../format.js';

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

function ChatMessage({ c }) {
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
        <div className="chat-msg__text">{c.text}</div>
      </div>
    </div>
  );
}

// A single COT EVENTS / AUDIT row. onClick (geo events: fly the map there)
// and actions (e.g. the reply button) are optional — AUDIT rows pass neither.
function FeedRow({ icon, severity, title, detail, meta, onClick, actions }) {
  return (
    <div
      className={`feed-row feed-row--${severity || 'info'}`}
      onClick={onClick}
      style={onClick ? { cursor: 'pointer' } : undefined}
      title={onClick ? 'Click to go to on the map' : undefined}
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

const EVENT_ICON = {
  'geofence-enter': '⬡',
  'geofence-exit': '⬡',
  delete: '␡',
  mission: '◆',
  alert: '⚠',
};

export default function Comms({ chat, cotEvents, audit, onSent, members, chatTarget, onGoTo }) {
  const [tab, setTab] = useState('chat');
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

  // "Reply" pre-fills the chat composer with an @claude prompt about the event.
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
          {visibleEvents.length > 0 && (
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
          {visibleEvents.length === 0 ? (
            <div className="comms__empty">
              <div className="comms__empty-title">No events</div>
              Geofence crossings, object deletions, mission changes and emergencies appear here as they happen.
            </div>
          ) : (
            visibleEvents.map((e) => (
              <FeedRow
                key={e.id}
                icon={EVENT_ICON[e.kind] ?? '•'}
                severity={e.severity}
                title={e.title}
                detail={e.detail}
                meta={relativeTime(e.at)}
                onClick={
                  onGoTo && Number.isFinite(e.lat) && Number.isFinite(e.lon)
                    ? () => onGoTo({ lat: e.lat, lon: e.lon })
                    : undefined
                }
                actions={
                  <button
                    type="button"
                    className="btn btn--ghost btn--sm"
                    title="Reply — ask the Claude assistant about this event"
                    aria-label="Reply to this event in chat"
                    onClick={(clickEv) => {
                      clickEv.stopPropagation();
                      replyToEvent(e);
                    }}
                  >
                    ↩
                  </button>
                }
              />
            ))
          )}
        </div>
      )}

      {tab === 'audit' && (
        <div className="comms__body comms__body--feed">
          {audits.length === 0 ? (
            <div className="comms__empty">
              <div className="comms__empty-title">No audit entries</div>
              Administrative actions — user, plugin, mission, channel, certificate and settings changes — are logged here.
            </div>
          ) : (
            audits.map((a) => (
              <FeedRow
                key={a.id}
                icon="❏"
                severity="info"
                title={`${a.actor} · ${a.action}`}
                detail={a.detail ? `${a.target} — ${a.detail}` : a.target}
                meta={relativeTime(a.at)}
              />
            ))
          )}
        </div>
      )}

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
                    <div className="chat-msg__text" style={{ whiteSpace: 'pre-wrap' }}>{n.text}</div>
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
              messages.map((c, i) => <ChatMessage key={`${c.uid}-${i}`} c={c} />)
            )}
          </>
        )}
      </div>
      )}

      {tab === 'chat' && (
      <form className="comms__composer" onSubmit={send}>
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
          }}
          maxLength={2000}
        />
        <button type="submit" className="btn btn--sm comms__send" disabled={sending || !draft.trim()}>
          {sending ? (sub === 'notes' ? 'Adding' : 'Sending') : sub === 'notes' ? 'Add Note' : 'Send'}
        </button>
        {sendError && <span className="comms__send-error">{sendError}</span>}
      </form>
      )}
    </section>
  );
}
