import { useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { getAllGatewayLogs, getAllGatewayMessages, getAllGatewayChatQueue } from '../api.js';

const overlay = {
  position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.55)', zIndex: 1000,
  display: 'flex', alignItems: 'center', justifyContent: 'center',
};
const panel = {
  width: 'min(1100px, 96vw)', maxHeight: '88vh', display: 'flex', flexDirection: 'column',
  background: 'var(--panel, #12151c)', border: '1px solid rgba(255,255,255,0.14)',
  borderRadius: 10, overflow: 'hidden',
};
const head = {
  display: 'flex', alignItems: 'center', gap: 10, padding: '10px 14px',
  borderBottom: '1px solid rgba(255,255,255,0.1)',
};

/** Fleet-wide: EVERY gateway's streamed daemon log at once. */
export function GatewayAllLogsModal({ onClose }) {
  const [data, setData] = useState(null); // { gateways, combined }
  const [mode, setMode] = useState('per-gateway'); // 'per-gateway' | 'combined'
  const [query, setQuery] = useState('');

  useEffect(() => {
    let cancelled = false;
    const load = async () => {
      try {
        const r = await getAllGatewayLogs();
        if (!cancelled) setData(r);
      } catch { /* keep last */ }
    };
    load();
    const t = setInterval(load, 4000);
    return () => { cancelled = true; clearInterval(t); };
  }, []);

  const filteredCombined = (data?.combined ?? '')
    .split('\n')
    .filter((l) => !query || l.toLowerCase().includes(query.toLowerCase()))
    .join('\n');

  return createPortal(
    <div style={overlay} onClick={onClose}>
      <div onClick={(e) => e.stopPropagation()} style={panel}>
        <div style={head}>
          <b style={{ flex: 1 }}>All gateway logs · every gateway at once</b>
          <input
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="filter lines…"
            style={{ background: 'rgba(255,255,255,0.06)', border: '1px solid rgba(255,255,255,0.15)', borderRadius: 6, padding: '4px 8px', color: 'inherit', fontSize: 11 }}
          />
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setMode(mode === 'combined' ? 'per-gateway' : 'combined')}>
            {mode === 'combined' ? 'Per-gateway' : 'Combined'}
          </button>
          <span className="page-head__sub" style={{ fontSize: 11 }}>live · newest first</span>
          <button type="button" className="btn btn--ghost btn--sm" onClick={onClose}>Close</button>
        </div>
        <div style={{ overflow: 'auto', flex: 1, padding: 12 }}>
          {data === null && <div style={{ opacity: 0.6 }}>Loading…</div>}
          {mode === 'combined' ? (
            <pre style={{ margin: 0, fontSize: 11, lineHeight: 1.45, whiteSpace: 'pre-wrap', wordBreak: 'break-word' }}>
              {filteredCombined || 'No logs yet.'}
            </pre>
          ) : (
            (data?.gateways ?? []).map((g) => (
              <section key={g.id} style={{ marginBottom: 14 }}>
                <div style={{ fontWeight: 700, fontSize: 12, marginBottom: 4 }}>
                  {g.name} <span style={{ opacity: 0.5, fontWeight: 400 }}>({g.id})</span>
                  {g.truncated && <span style={{ opacity: 0.5, fontWeight: 400 }}> · truncated</span>}
                </div>
                <pre style={{ margin: 0, fontSize: 11, lineHeight: 1.45, whiteSpace: 'pre-wrap', wordBreak: 'break-word', background: 'rgba(0,0,0,0.3)', borderRadius: 6, padding: 8 }}>
                  {g.exists ? (g.log.split('\n').reverse().join('\n') || '(empty)') : 'No logs yet — this gateway hasn’t pushed any.'}
                </pre>
              </section>
            ))
          )}
        </div>
      </div>
    </div>,
    document.body,
  );
}

const cell = { padding: 6 };
const th = { padding: 6 };

/** Fleet-wide: EVERY gateway's message queue at once — universal in/out audit
 * + durable outbound mesh-chat queue, across all nodes. */
export function GatewayAllQueuesModal({ onClose }) {
  const [tab, setTab] = useState('audit'); // 'audit' | 'outbound'
  const [dir, setDir] = useState(''); // '' | inbound | outbound
  const [type, setType] = useState(''); // '' | chat | position | nodeinfo | telemetry
  const [query, setQuery] = useState('');
  const [audit, setAudit] = useState(null);
  const [queue, setQueue] = useState(null);

  // Only fetch whichever tab is actually visible — fetching + setState-ing
  // BOTH every 4s regardless of which one you're looking at was forcing two
  // extra re-renders of this (up-to-1000-row) modal per tick for data no one
  // was seeing. Re-runs (and switches which endpoint it polls) the moment the
  // tab changes, since `tab` is now a dependency.
  useEffect(() => {
    let cancelled = false;
    const load = async () => {
      try {
        if (tab === 'audit') {
          const a = await getAllGatewayMessages({ direction: dir || undefined, messageType: type || undefined, limit: 1000 });
          if (!cancelled) setAudit(Array.isArray(a) ? a : []);
        } else {
          const q = await getAllGatewayChatQueue({ limit: 1000 });
          if (!cancelled) setQueue(Array.isArray(q) ? q : []);
        }
      } catch { /* keep last */ }
    };
    load();
    const t = setInterval(load, 4000);
    return () => { cancelled = true; clearInterval(t); };
  }, [dir, type, tab]);

  const match = (s) => !query || String(s ?? '').toLowerCase().includes(query.toLowerCase());
  const auditRows = (audit ?? []).filter((m) =>
    match(m.gatewayName) || match(m.sender) || match(m.text) || match(m.channel) || match(m.outcome));
  const queueRows = (queue ?? []).filter((i) =>
    match(i.gatewayName) || match(i.senderCallsign) || match(i.text) || match(i.channel) || match(i.status));

  return createPortal(
    <div style={overlay} onClick={onClose}>
      <div onClick={(e) => e.stopPropagation()} style={panel}>
        <div style={head}>
          <b style={{ flex: 1 }}>All queues · every gateway &amp; node at once</b>
          <input
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="filter…"
            style={{ background: 'rgba(255,255,255,0.06)', border: '1px solid rgba(255,255,255,0.15)', borderRadius: 6, padding: '4px 8px', color: 'inherit', fontSize: 11 }}
          />
          <span className="page-head__sub" style={{ fontSize: 11 }}>live</span>
          <button type="button" className="btn btn--ghost btn--sm" onClick={onClose}>Close</button>
        </div>
        <div style={{ display: 'flex', gap: 8, padding: '8px 14px', borderBottom: '1px solid rgba(255,255,255,0.08)', flexWrap: 'wrap', alignItems: 'center' }}>
          <button type="button" className={`btn btn--sm ${tab === 'audit' ? '' : 'btn--ghost'}`} onClick={() => setTab('audit')}>Message audit (in/out)</button>
          <button type="button" className={`btn btn--sm ${tab === 'outbound' ? '' : 'btn--ghost'}`} onClick={() => setTab('outbound')}>Outbound mesh queue</button>
          {tab === 'audit' && (
            <>
              <select value={dir} onChange={(e) => setDir(e.target.value)} style={{ fontSize: 11 }}>
                <option value="">any direction</option>
                <option value="inbound">inbound ←</option>
                <option value="outbound">outbound →</option>
              </select>
              <select value={type} onChange={(e) => setType(e.target.value)} style={{ fontSize: 11 }}>
                <option value="">any type</option>
                <option value="chat">chat</option>
                <option value="position">position</option>
                <option value="nodeinfo">nodeinfo</option>
                <option value="telemetry">telemetry</option>
              </select>
            </>
          )}
        </div>
        <div style={{ overflow: 'auto', flex: 1 }}>
          {tab === 'audit' ? (
            <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: 11 }}>
              <thead>
                <tr style={{ textAlign: 'left', borderBottom: '1px solid rgba(255,255,255,0.12)' }}>
                  <th style={th}>Gateway</th><th style={th}>Dir</th><th style={th}>Type</th><th style={th}>Idx</th>
                  <th style={th}>Channel</th><th style={th}>Sender</th><th style={th}>Text</th><th style={th}>Bridged</th>
                  <th style={th}>State</th><th style={th}>Detail</th><th style={th}>Time</th>
                </tr>
              </thead>
              <tbody>
                {auditRows.map((m, i) => (
                  <tr key={m.id ?? i} style={{ borderBottom: '1px solid rgba(255,255,255,0.06)' }}>
                    <td style={cell}>{m.gatewayName}</td>
                    <td style={cell}>{m.direction === 'outbound' ? '→' : '←'}</td>
                    <td style={cell}>{m.messageType || 'chat'}</td>
                    <td style={cell}>{m.index}</td>
                    <td style={cell}>{m.channel}</td>
                    <td style={cell}>{m.sender}</td>
                    <td style={{ ...cell, maxWidth: 240, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{m.text}</td>
                    <td style={cell}>{m.bridged ? '✓' : '✕'}</td>
                    <td style={cell}><b>{m.outcome}</b></td>
                    <td style={{ ...cell, maxWidth: 200, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{m.detail || ''}</td>
                    <td style={cell}>{m.updatedAt || m.createdAt}</td>
                  </tr>
                ))}
                {auditRows.length === 0 && <tr><td colSpan={11} style={{ padding: 12, opacity: 0.6 }}>{audit === null ? 'Loading…' : 'No messages across any gateway yet.'}</td></tr>}
              </tbody>
            </table>
          ) : (
            <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: 11 }}>
              <thead>
                <tr style={{ textAlign: 'left', borderBottom: '1px solid rgba(255,255,255,0.12)' }}>
                  <th style={th}>Gateway</th><th style={th}>Status</th><th style={th}>Idx</th><th style={th}>Channel</th>
                  <th style={th}>Sender</th><th style={th}>Text</th><th style={th}>Attempts</th><th style={th}>Queued</th><th style={th}>Sent</th><th style={th}>Acked</th><th style={th}>Reason</th>
                </tr>
              </thead>
              <tbody>
                {queueRows.map((it, i) => (
                  <tr key={it.id ?? i} style={{ borderBottom: '1px solid rgba(255,255,255,0.06)' }}>
                    <td style={cell}>{it.gatewayName}</td>
                    <td style={cell}><b>{it.status}</b></td>
                    <td style={cell}>{it.index}</td>
                    <td style={cell}>{it.channel}</td>
                    <td style={cell}>{it.senderCallsign}</td>
                    <td style={{ ...cell, maxWidth: 240, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{it.text}</td>
                    <td style={cell}>{it.attempts}</td>
                    <td style={cell}>{it.enqueuedAt}</td>
                    <td style={cell}>{it.sentAt ?? ''}</td>
                    <td style={cell}>{it.ackedAt ?? ''}</td>
                    <td style={{ ...cell, maxWidth: 200, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{it.failureReason ?? ''}</td>
                  </tr>
                ))}
                {queueRows.length === 0 && <tr><td colSpan={11} style={{ padding: 12, opacity: 0.6 }}>{queue === null ? 'Loading…' : 'No queued messages across any gateway.'}</td></tr>}
              </tbody>
            </table>
          )}
        </div>
      </div>
    </div>,
    document.body,
  );
}
