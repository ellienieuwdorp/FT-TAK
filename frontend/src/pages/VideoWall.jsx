// Video wall — a CCTV/NVR-style grid of browser-playable feeds, opened in its
// own tab. Per-cell right-click menu (fullscreen / reload / mute / hide / copy
// URL) and a settings panel: "auto-add new feeds" (off → a manual selection,
// new live feeds don't barge in). All view state is per-browser (localStorage).

import { useEffect, useRef, useState } from 'react';
import { getVideos, getToken, getRecordingState, setFeedRecord } from '../api.js';
import { StreamPlayer, playbackUrl, feedUrl, isBrowserPlayable, gatewayPath } from '../components/VideoTool.jsx';

const LAYOUTS = [1, 2, 3, 4];
const lsGet = (k, d) => { try { return JSON.parse(localStorage.getItem(k)) ?? d; } catch { return d; } };
const lsSet = (k, v) => { try { localStorage.setItem(k, JSON.stringify(v)); } catch { /* quota */ } };

export default function VideoWall() {
  const [feeds, setFeeds] = useState([]);
  const [cols, setCols] = useState(() => lsGet('fttak.wall.cols', 2));
  const [autoAdd, setAutoAdd] = useState(() => lsGet('fttak.wall.autoAdd', true));
  const [hidden, setHidden] = useState(() => lsGet('fttak.wall.hidden', [])); // ids excluded when auto-add on
  const [selected, setSelected] = useState(() => lsGet('fttak.wall.selected', [])); // ids shown when auto-add off
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [menu, setMenu] = useState(null); // { x, y, feed }
  const [muted, setMuted] = useState({}); // id -> bool
  const [nonce, setNonce] = useState({}); // id -> number (reload key)
  const [recState, setRecState] = useState({ all: false, paths: [] });
  const cellRefs = useRef({});
  const isRecording = (f) => {
    const p = gatewayPath(f);
    return !!p && (recState.all || recState.paths.includes(p));
  };

  useEffect(() => {
    if (!getToken()) { window.location.href = '/'; return undefined; }
    let alive = true;
    const load = async () => {
      const list = await getVideos();
      if (alive && Array.isArray(list)) setFeeds(list.filter(isBrowserPlayable));
      const r = await getRecordingState();
      if (alive && r) setRecState({ all: !!r.all, paths: Array.isArray(r.paths) ? r.paths : [] });
    };
    load();
    const t = setInterval(load, 5000);
    const close = () => setMenu(null);
    window.addEventListener('click', close);
    return () => { alive = false; clearInterval(t); window.removeEventListener('click', close); };
  }, []);

  const save = (k, v, setter) => { setter(v); lsSet(k, v); };

  // Is a feed shown on the wall? auto-add on → everything except hidden;
  // off → only the ticked selection.
  const isShown = (f) => (autoAdd ? !hidden.includes(f.id) : selected.includes(f.id));
  const shown = feeds.filter(isShown);

  // One toggle for both modes, so un-hiding a feed is a single tick.
  const setShown = (f, on) => {
    if (autoAdd) {
      save('fttak.wall.hidden', on ? hidden.filter((id) => id !== f.id) : [...hidden, f.id], setHidden);
    } else {
      save('fttak.wall.selected', on ? [...selected, f.id] : selected.filter((id) => id !== f.id), setSelected);
    }
  };

  const onContext = (e, feed) => {
    e.preventDefault();
    setMenu({ x: Math.min(e.clientX, window.innerWidth - 190), y: e.clientY, feed });
  };

  const act = {
    fullscreen: (f) => cellRefs.current[f.id]?.requestFullscreen?.(),
    reload: (f) => setNonce((n) => ({ ...n, [f.id]: (n[f.id] ?? 0) + 1 })),
    toggleMute: (f) => setMuted((m) => ({ ...m, [f.id]: !(m[f.id] ?? true) })),
    hide: (f) => {
      if (autoAdd) save('fttak.wall.hidden', [...hidden, f.id], setHidden);
      else save('fttak.wall.selected', selected.filter((id) => id !== f.id), setSelected);
    },
    copy: (f) => navigator.clipboard?.writeText(feedUrl(f)),
    record: async (f) => {
      const p = gatewayPath(f);
      if (!p) return;
      await setFeedRecord(p, !isRecording(f));
      const r = await getRecordingState();
      if (r) setRecState({ all: !!r.all, paths: Array.isArray(r.paths) ? r.paths : [] });
    },
  };

  return (
    <div className="wall">
      <header className="wall__bar">
        <strong className="wall__title">FT-TAK <span className="wall__tk">VIDEO WALL</span></strong>
        <span className="wall__count">{shown.length} / {feeds.length} feeds</span>
        <div className="wall__layouts">
          {LAYOUTS.map((c) => (
            <button key={c} type="button" className={`wall__layout ${cols === c ? 'wall__layout--on' : ''}`}
              onClick={() => save('fttak.wall.cols', c, setCols)}>{c}×{c}</button>
          ))}
          <button type="button" className={`wall__layout ${settingsOpen ? 'wall__layout--on' : ''}`}
            onClick={(e) => { e.stopPropagation(); setSettingsOpen((o) => !o); }} title="Wall settings">⚙</button>
        </div>
      </header>

      {settingsOpen && (
        <div className="wall__settings" onClick={(e) => e.stopPropagation()}>
          <label className="wall__set-row">
            <input type="checkbox" checked={autoAdd}
              onChange={(e) => save('fttak.wall.autoAdd', e.target.checked, setAutoAdd)} />
            <span><b>Auto-add new feeds</b> — show every live feed automatically. Off: only the feeds you tick below.</span>
          </label>
          <div className="wall__set-row" style={{ flexDirection: 'column', gap: 8 }}>
            <span className="wall__count">Shown on wall {autoAdd ? '(untick to hide)' : '(tick to show)'}:</span>
            <div className="wall__picker">
              {feeds.length === 0 && <span className="wall__count">No browser-playable feeds.</span>}
              {feeds.map((f) => (
                <label key={f.id} className="wall__pick">
                  <input type="checkbox" checked={isShown(f)} onChange={(e) => setShown(f, e.target.checked)} />
                  {f.alias}
                </label>
              ))}
            </div>
          </div>
        </div>
      )}

      {shown.length === 0 ? (
        <div className="wall__empty">
          {autoAdd
            ? 'No browser-playable feeds are live. Publish one to the gateway, or add an HLS/HTTPS feed.'
            : 'No feeds selected — open ⚙ settings and tick the feeds to show.'}
        </div>
      ) : (
        <div className="wall__grid" style={{ gridTemplateColumns: `repeat(${cols}, 1fr)` }}>
          {shown.map((f) => (
            <div className="wall__cell" key={f.id} ref={(el) => { cellRefs.current[f.id] = el; }}
              onContextMenu={(e) => onContext(e, f)}>
              <StreamPlayer key={`${f.id}:${nonce[f.id] ?? 0}`} url={playbackUrl(f)} protocol={f.protocol}
                height="100%" muted={muted[f.id] ?? true} />
              <div className="wall__label"><span className="wall__dot" /> {f.alias}{isRecording(f) && <span style={{ color: '#ff5a5a', marginLeft: 6, fontWeight: 700 }}>● REC</span>}</div>
            </div>
          ))}
        </div>
      )}

      {menu && (
        <div className="wall__menu" style={{ left: menu.x, top: menu.y }} onClick={(e) => e.stopPropagation()}>
          <button type="button" onClick={() => { act.fullscreen(menu.feed); setMenu(null); }}>⛶ Fullscreen</button>
          <button type="button" onClick={() => { act.reload(menu.feed); setMenu(null); }}>↻ Reload</button>
          <button type="button" onClick={() => { act.toggleMute(menu.feed); setMenu(null); }}>
            {(muted[menu.feed.id] ?? true) ? '🔊 Unmute' : '🔇 Mute'}
          </button>
          {gatewayPath(menu.feed) && (
            <button type="button" disabled={recState.all}
              onClick={() => { act.record(menu.feed); setMenu(null); }}>
              {recState.all ? '⏺ Recording (all)' : isRecording(menu.feed) ? '⏹ Stop recording' : '⏺ Record'}
            </button>
          )}
          <button type="button" onClick={() => { act.copy(menu.feed); setMenu(null); }}>⧉ Copy stream URL</button>
          <button type="button" onClick={() => { act.hide(menu.feed); setMenu(null); }}>✕ Hide from wall</button>
        </div>
      )}
    </div>
  );
}
