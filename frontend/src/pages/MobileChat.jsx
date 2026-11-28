// Mobile chat: the full-screen GeoChat view for phones (no map). Reuses the
// same chat pipeline as the desktop Comms panel — history comes from App via
// GET /api/chat, the composer posts to POST /api/chat, onSent refetches. A
// recipient selector sends direct messages to a connected member.

import { useEffect, useMemo, useRef, useState } from 'react';
import { sendChat } from '../api.js';
import { initial, relativeTime } from '../format.js';

export default function MobileChat({ chat, members, connState, onSent }) {
  const messages = chat ?? [];
  const [draft, setDraft] = useState('');
  const [toUid, setToUid] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState(null);
  const bodyRef = useRef(null);

  const recipients = useMemo(
    () => (members ?? []).filter((m) => String(m.callsign ?? '').trim()),
    [members]
  );
  const recipient = recipients.find((m) => m.uid === toUid) ?? null;

  // Pin to newest on new traffic.
  useEffect(() => {
    const el = bodyRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, [messages.length]);

  const send = async (e) => {
    e.preventDefault();
    const text = draft.trim();
    if (!text || sending) return;
    setSending(true);
    setError(null);
    const res = await sendChat(text, recipient?.callsign ?? null, recipient?.uid ?? null);
    setSending(false);
    if (res.ok) {
      setDraft('');
      if (onSent) onSent();
    } else {
      setError(res.body?.error || 'Send failed — check the link.');
    }
  };

  const connected = connState === 'connected';

  return (
    <div className="mchat">
      <div className="mchat__head">
        <span className={`mchat__dot ${connected ? '' : 'mchat__dot--off'}`} />
        {connected ? 'LIVE' : 'OFFLINE'}
        <span className="mchat__count">All Chat Rooms</span>
      </div>

      <div className="mchat__body" ref={bodyRef}>
        {messages.length === 0 ? (
          <div className="mchat__empty">
            <div className="mchat__empty-title">No traffic</div>
            Messages from the net appear here.
          </div>
        ) : (
          messages.map((c, i) => {
            const who = c.senderCallsign || c.senderUid || 'UNKNOWN';
            return (
              <div className="mchat__msg" key={`${c.uid}-${i}`}>
                <span className="mchat__avatar">{initial(who)}</span>
                <div className="mchat__msg-body">
                  <div className="mchat__msg-head">
                    <span className="mchat__who">{who}</span>
                    {c.room && c.room !== 'All Chat Rooms' && (
                      <span className="mchat__dm" title={`Direct · ${c.room}`}>→ {c.room}</span>
                    )}
                    <span className="mchat__time">{relativeTime(c.sentAt)}</span>
                  </div>
                  <div className="mchat__text">{c.text}</div>
                </div>
              </div>
            );
          })
        )}
      </div>

      <form className="mchat__composer" onSubmit={send}>
        <select
          className="mchat__to"
          value={toUid}
          onChange={(e) => setToUid(e.target.value)}
          aria-label="Recipient"
        >
          <option value="">Everyone</option>
          {recipients.map((m) => (
            <option key={m.uid} value={m.uid}>
              DM: {m.callsign}
            </option>
          ))}
        </select>
        <div className="mchat__row">
          <input
            type="text"
            inputMode="text"
            placeholder={recipient ? `DM ${recipient.callsign}…` : 'Message everyone…'}
            value={draft}
            onChange={(e) => {
              setDraft(e.target.value);
              setError(null);
            }}
            maxLength={2000}
          />
          <button type="submit" className="btn mchat__send" disabled={sending || !draft.trim()}>
            {sending ? '…' : 'Send'}
          </button>
        </div>
        {error && <span className="mchat__error">{error}</span>}
      </form>
    </div>
  );
}
