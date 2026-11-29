// Video wall — a CCTV/NVR-style grid of every browser-playable feed, meant to
// be opened in its own tab (link from the Video tool / MediaMTX manager). Polls
// the feed list so cells appear/disappear as streams go live/idle. Each cell
// reuses the operator player (gated /hls/ via the FT-TAK session).

import { useEffect, useState } from 'react';
import { getVideos, getToken } from '../api.js';
import { StreamPlayer, playbackUrl, isBrowserPlayable } from '../components/VideoTool.jsx';

const LAYOUTS = [
  { cols: 1, label: '1×1' },
  { cols: 2, label: '2×2' },
  { cols: 3, label: '3×3' },
  { cols: 4, label: '4×4' },
];

export default function VideoWall() {
  const [feeds, setFeeds] = useState([]);
  const [cols, setCols] = useState(() => Number(localStorage.getItem('fttak.wall.cols')) || 2);

  useEffect(() => {
    if (!getToken()) {
      window.location.href = '/'; // not signed in — bounce to the app/login
      return undefined;
    }
    let alive = true;
    const load = async () => {
      const list = await getVideos();
      if (alive && Array.isArray(list)) setFeeds(list.filter(isBrowserPlayable));
    };
    load();
    const t = setInterval(load, 5000);
    return () => {
      alive = false;
      clearInterval(t);
    };
  }, []);

  const setGrid = (c) => {
    setCols(c);
    localStorage.setItem('fttak.wall.cols', String(c));
  };

  return (
    <div className="wall">
      <header className="wall__bar">
        <strong className="wall__title">FT-TAK <span className="wall__tk">VIDEO WALL</span></strong>
        <span className="wall__count">{feeds.length} feed{feeds.length === 1 ? '' : 's'}</span>
        <div className="wall__layouts">
          {LAYOUTS.map((l) => (
            <button
              key={l.cols}
              type="button"
              className={`wall__layout ${cols === l.cols ? 'wall__layout--on' : ''}`}
              onClick={() => setGrid(l.cols)}
            >
              {l.label}
            </button>
          ))}
        </div>
      </header>

      {feeds.length === 0 ? (
        <div className="wall__empty">
          No browser-playable feeds are live. Publish one to the gateway, or add an HLS/HTTPS feed.
        </div>
      ) : (
        <div className="wall__grid" style={{ gridTemplateColumns: `repeat(${cols}, 1fr)` }}>
          {feeds.map((f) => (
            <div className="wall__cell" key={f.id}>
              <StreamPlayer url={playbackUrl(f)} protocol={f.protocol} height="100%" />
              <div className="wall__label">
                <span className="wall__dot" /> {f.alias}
              </div>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
