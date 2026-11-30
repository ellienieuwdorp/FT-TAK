import { useEffect, useRef, useState } from 'react';
import {
  getVideos, createVideo, updateVideo, deleteVideo, sendVideo, addVideoToMission,
  getVideoRecordings, fetchRecordingBlob, deleteVideoRecording, downloadVideoRecording,
  getChannels, getToken, getRecordingState, setFeedRecord,
} from '../api.js';
import { coord, dateTime } from '../format.js';
import { useConfirm } from './ConfirmDialog.jsx';

// Operator map video tool: one rail button opens the feed/recordings panel
// (left, beside the rail); selecting or creating a feed opens the EDITOR on the
// right (docked beside the roster). Feeds are the same records as Admin →
// Video Streams; a positioned, active feed is also a b-i-v CoT marker on every
// map (web + ATAK), and the editor's actions broadcast the feed, send it to a
// channel, or attach it to a mission.
//
// Self-contained like MapDrawTools/FocusAreaTool/ElevationTool: owns its rail
// button, map handlers and panels. Cross-component requests arrive on the
// fttak:* window bus: 'fttak:create-at' {kind:'video'} (context menu "Place
// video feed here"), 'fttak:video-watch' / 'fttak:video-edit' {uid} (video pin
// menu, roster rows), 'fttak:videos-changed' (any mutation, announced back).

const BROWSER_PLAYABLE = new Set(['hls', 'https']);

const PROTOCOLS = [
  { value: 'rtsp', label: 'RTSP' },
  { value: 'rtmp', label: 'RTMP' },
  { value: 'hls', label: 'HLS' },
  { value: 'https', label: 'HTTPS' },
];

// Standard port per scheme, used when a pasted URL names none.
const SCHEME_PORTS = { rtsp: 554, rtsps: 554, rtmp: 1935, rtmps: 1935, http: 80, https: 443 };

/**
 * Parse a pasted stream URL ("rtsp://host:1935/app/stream") into form fields,
 * so the Address box accepts whole URLs. Returns null for anything that isn't
 * a recognisable stream URL — plain hostnames keep typing through unchanged.
 * .m3u8 URLs map to HLS whatever their http(s) scheme.
 */
function parseFeedUrl(raw) {
  const m = /^\s*([a-z][a-z0-9+.-]*):\/\/([^/\s:?#]+)(?::(\d+))?(\/?\S*)\s*$/i.exec(raw ?? '');
  if (!m) return null;
  const scheme = m[1].toLowerCase();
  const path = (m[4] ?? '').replace(/^\//, '');
  const protocol = /\.m3u8(\?|$)/i.test(path) ? 'hls'
    : scheme.startsWith('rtsp') ? 'rtsp'
      : scheme.startsWith('rtmp') ? 'rtmp'
        : scheme === 'https' ? 'https'
          : null;
  if (!protocol) return null;
  return { protocol, address: m[2], port: m[3] ? Number(m[3]) : SCHEME_PORTS[scheme] ?? 554, path };
}

const BLANK = {
  alias: '', protocol: 'rtsp', address: '', port: 8554, path: '',
  roverPort: '', rtspReliable: false, networkTimeout: 10000, bufferTime: -1,
  active: true, lat: null, lon: null,
};

const videosChanged = () => window.dispatchEvent(new CustomEvent('fttak:videos-changed'));

function toForm(v) {
  return {
    id: v.id,
    uid: v.uid,
    alias: v.alias ?? '',
    protocol: v.protocol ?? 'rtsp',
    address: v.address ?? '',
    port: v.port ?? 8554,
    path: v.path ?? '',
    roverPort: v.roverPort ?? '',
    rtspReliable: !!v.rtspReliable,
    networkTimeout: v.networkTimeout ?? 10000,
    bufferTime: v.bufferTime ?? -1,
    active: v.active !== false,
    lat: v.lat ?? null,
    lon: v.lon ?? null,
  };
}

function toBody(f) {
  return {
    alias: f.alias.trim(),
    protocol: f.protocol,
    address: f.address.trim(),
    port: Number(f.port) || 8554,
    path: String(f.path ?? '').trim(),
    // Blank rover port → -1: the PUT merge treats null as "keep", and the
    // server normalizes negatives to unset — the only way to clear it.
    roverPort: f.roverPort === '' || f.roverPort == null ? -1 : Number(f.roverPort),
    rtspReliable: !!f.rtspReliable,
    networkTimeout: Number(f.networkTimeout) || 10000,
    // Blank → null (unchanged); Number('') is 0, which would silently set a
    // 0 ms buffer on every ATAK client.
    bufferTime: f.bufferTime === '' || f.bufferTime == null ? null : Number(f.bufferTime),
    active: !!f.active,
    lat: f.lat,
    lon: f.lon,
    clearPosition: f.lat == null,
  };
}

export function feedUrl(f) {
  const path = String(f.path ?? '').replace(/^\//, '');
  return `${f.protocol}://${f.address}:${f.port}/${path}`;
}

// What the browser player actually loads: "hls" is a registry label, not a URL
// scheme — fetch the manifest over https (hls:// would fail in hls.js and
// Safari alike). Copy-URL keeps the raw feedUrl.
export function playbackUrl(f) {
  const path = String(f.path ?? '').replace(/^\//, '');
  // Gateway (MediaMTX) HLS is served same-origin through the web container's
  // /hls/ proxy (gated by the FT-TAK session); its port 8888 is internal only.
  if (f.protocol === 'hls' && Number(f.port) === 8888) {
    return `/hls/${path}`;
  }
  const scheme = f.protocol === 'hls' ? 'https' : f.protocol;
  return `${scheme}://${f.address}:${f.port}/${path}`;
}

/** True when the feed can play in a browser (HLS/HTTPS or the gateway proxy). */
export function isBrowserPlayable(f) {
  return BROWSER_PLAYABLE.has(f.protocol);
}

/** The MediaMTX gateway path name for a gateway feed (recordable), else null. */
export function gatewayPath(f) {
  if (f.protocol === 'hls' && Number(f.port) === 8888) {
    return String(f.path ?? '').replace(/\/index\.m3u8$/i, '').replace(/^\//, '');
  }
  if (String(f.uid ?? '').startsWith('mtx-')) return f.uid.slice(4);
  return null;
}

/**
 * Live stream player. Native <video> plays https sources everywhere and HLS in
 * Safari; hls.js (lazy-loaded) covers HLS in Chrome/Firefox. RTSP/RTMP cannot
 * play in a browser — callers show the "Plays in ATAK / VLC" note instead.
 */
export function StreamPlayer({ url, protocol, height, muted = true }) {
  const videoRef = useRef(null);
  const [err, setErr] = useState(null);

  useEffect(() => {
    if (videoRef.current) videoRef.current.muted = muted;
  }, [muted]);

  useEffect(() => {
    const el = videoRef.current;
    if (!el) return undefined;
    setErr(null);
    // Same-origin /hls/ feeds are FT-TAK-session-gated (nginx auth_request), so
    // every manifest/segment must carry the bearer — force hls.js (native
    // <video> can't set request headers) and attach it via xhrSetup.
    const gated = url.startsWith('/hls/');
    const isHls = protocol === 'hls' || gated || /\.m3u8(\?|$)/.test(url);
    if (isHls && (gated || !el.canPlayType('application/vnd.apple.mpegurl'))) {
      let hls = null;
      let cancelled = false;
      import('hls.js')
        .then(({ default: Hls }) => {
          if (cancelled) return;
          if (!Hls.isSupported()) {
            setErr('This browser cannot play HLS.');
            return;
          }
          hls = new Hls(gated ? {
            // Same-origin, but be explicit so MediaMTX's Secure/SameSite=None/
            // Partitioned cookieCheck cookie round-trips on the manifest retry.
            xhrSetup: (xhr) => {
              xhr.withCredentials = true;
              const t = getToken();
              if (t) xhr.setRequestHeader('Authorization', `Bearer ${t}`);
            },
          } : undefined);
          hls.loadSource(url);
          hls.attachMedia(el);
          hls.on(Hls.Events.ERROR, (_evt, data) => {
            if (data?.fatal) setErr('Stream unavailable.');
          });
        })
        .catch(() => setErr('HLS player failed to load.'));
      return () => {
        cancelled = true;
        hls?.destroy();
      };
    }
    el.src = url;
    return () => {
      el.removeAttribute('src');
      el.load?.();
    };
  }, [url, protocol]);

  return (
    <div>
      <video
        ref={videoRef}
        className="video-tool__player"
        controls
        autoPlay
        playsInline
        muted
        style={height ? { height, maxHeight: 'none' } : undefined}
      />
      {err && <div className="video-tool__err">{err}</div>}
    </div>
  );
}

/**
 * A draggable, resizable player window for one feed. Multiple may be open at
 * once; they cascade by index. Fixed-positioned (viewport-relative) so the
 * clientX/Y drag maths line up — the tool mounts inside the 56px map rail.
 */
function PlayerWindow({ feed, index, railOpen, onClose }) {
  const [pos, setPos] = useState(() => ({
    x: (railOpen ? 404 : 60) + index * 30,
    y: 64 + index * 30,
  }));
  const [size, setSize] = useState({ w: 380, h: 260 });
  const posRef = useRef(pos);
  posRef.current = pos;
  const sizeRef = useRef(size);
  sizeRef.current = size;

  // Pointer drag: onMove gets the TOTAL delta from mousedown, applied to a
  // value captured ONCE at mousedown by the caller. (Reading live state inside
  // onMove compounds the delta every frame and flings the window off-screen.)
  const beginDrag = (e, onMove) => {
    if (e.target.closest('button')) return; // let the close button through
    e.preventDefault();
    e.stopPropagation();
    const sx = e.clientX;
    const sy = e.clientY;
    const move = (ev) => onMove(ev.clientX - sx, ev.clientY - sy);
    const up = () => {
      window.removeEventListener('mousemove', move);
      window.removeEventListener('mouseup', up);
    };
    window.addEventListener('mousemove', move);
    window.addEventListener('mouseup', up);
  };

  const onDrag = (e) => {
    const start = posRef.current; // captured once — not read per move
    beginDrag(e, (dx, dy) => setPos({
      x: Math.min(Math.max(start.x + dx, 0), window.innerWidth - 80),
      y: Math.min(Math.max(start.y + dy, 48), window.innerHeight - 48),
    }));
  };
  const onResize = (e) => {
    const s0 = sizeRef.current;
    const p0 = posRef.current;
    beginDrag(e, (dx, dy) => setSize({
      w: Math.min(Math.max(s0.w + dx, 240), window.innerWidth - p0.x - 8),
      h: Math.min(Math.max(s0.h + dy, 150), window.innerHeight - p0.y - 48),
    }));
  };

  return (
    <div className="video-tool__panel video-tool__panel--player" style={{ left: pos.x, top: pos.y, width: size.w }}>
      <div className="video-tool__head video-tool__drag" onMouseDown={onDrag} title="Drag to move">
        <strong>{feed.alias}</strong>
        <button type="button" className="btn btn--ghost btn--sm" onClick={() => onClose(feed.id)} aria-label="Close">
          ✕
        </button>
      </div>
      {BROWSER_PLAYABLE.has(feed.protocol) ? (
        <StreamPlayer url={playbackUrl(feed)} protocol={feed.protocol} height={size.h} />
      ) : (
        <div className="video-tool__hint">
          {feed.protocol.toUpperCase()} streams play in ATAK / VLC, not in a browser.
          <div className="form-actions" style={{ marginTop: 8 }}>
            <button
              type="button"
              className="btn btn--sm"
              onClick={() => navigator.clipboard?.writeText(feedUrl(feed))}
            >
              Copy stream URL
            </button>
          </div>
        </div>
      )}
      <div className="video-tool__resize" onMouseDown={onResize} title="Resize" />
    </div>
  );
}

/** One recording row — authenticated blob playback, lazy per click. */
function RecordingRow({ rec, onChanged }) {
  const [url, setUrl] = useState(null);
  const [busy, setBusy] = useState(false);
  const confirm = useConfirm();

  useEffect(() => () => { if (url) URL.revokeObjectURL(url); }, [url]);

  const play = async () => {
    if (url) {
      setUrl(null);
      return;
    }
    setBusy(true);
    const blob = await fetchRecordingBlob(rec.path);
    setBusy(false);
    if (blob) setUrl(URL.createObjectURL(blob));
  };

  const remove = async () => {
    if (!(await confirm(`Delete recording ${rec.name}?`))) return;
    await deleteVideoRecording(rec.path);
    onChanged();
  };

  const mb = (rec.sizeBytes / (1024 * 1024)).toFixed(1);
  return (
    <div className="video-tool__row">
      <div className="video-tool__rowmain">
        <span className="video-tool__name" title={rec.path}>{rec.name}</span>
        <span className="video-tool__meta">{mb} MB · {dateTime(rec.recordedAt)}</span>
      </div>
      <div className="video-tool__rowactions">
        <button type="button" className="btn btn--ghost btn--sm" onClick={play} title={url ? 'Stop' : 'Play'}>
          {busy ? '…' : url ? '■' : '▶'}
        </button>
        <button
          type="button"
          className="btn btn--ghost btn--sm"
          onClick={() => downloadVideoRecording(rec.path, rec.name)}
          title="Download"
        >
          ⬇
        </button>
        <button type="button" className="btn btn--ghost btn--sm" onClick={remove} title="Delete recording">
          ✕
        </button>
      </div>
      {url && <video className="video-tool__player" src={url} controls autoPlay playsInline />}
    </div>
  );
}

export default function VideoTool({ map, missionNames, onMissionsChanged }) {
  const confirm = useConfirm();
  const [open, setOpen] = useState(false);
  const [tab, setTab] = useState('feeds'); // feeds | recordings
  const [feeds, setFeeds] = useState([]);
  const [recordings, setRecordings] = useState([]);
  const [editing, setEditing] = useState(null); // editor form state, null = closed
  const [placing, setPlacing] = useState(false); // armed: next map click sets position
  const [placeFeed, setPlaceFeed] = useState(null); // armed: next map click positions THIS feed directly
  const [recState, setRecState] = useState({ all: false, paths: [] }); // gateway recording state
  const loadRecState = async () => {
    const r = await getRecordingState();
    if (r) setRecState({ all: !!r.all, paths: Array.isArray(r.paths) ? r.paths : [] });
  };
  const isRecording = (f) => {
    const p = gatewayPath(f);
    return !!p && (recState.all || recState.paths.includes(p));
  };
  const toggleRecord = async (f) => {
    const p = gatewayPath(f);
    if (!p) return;
    await setFeedRecord(p, !isRecording(f));
    loadRecState();
  };
  const [rowMenu, setRowMenu] = useState(null); // { x, y, feed } right-click menu
  useEffect(() => {
    if (!rowMenu) return undefined;
    const close = () => setRowMenu(null);
    window.addEventListener('click', close);
    return () => window.removeEventListener('click', close);
  }, [rowMenu]);
  const [watchers, setWatchers] = useState([]); // feeds being played, each its own window
  const openWatch = (feed) => setWatchers((w) => (w.some((x) => x.id === feed.id) ? w : [...w, feed]));
  const toggleWatch = (feed) =>
    setWatchers((w) => (w.some((x) => x.id === feed.id) ? w.filter((x) => x.id !== feed.id) : [...w, feed]));
  const closeWatch = (id) => setWatchers((w) => w.filter((x) => x.id !== id));
  const [channels, setChannels] = useState([]);
  const [sendChannel, setSendChannel] = useState('');
  const [sendMission, setSendMission] = useState('');
  const [feedback, setFeedback] = useState(null); // { ok, msg } editor feedback
  const [busy, setBusy] = useState(false);

  const placingRef = useRef(placing);
  placingRef.current = placing;
  const placeFeedRef = useRef(placeFeed);
  placeFeedRef.current = placeFeed;
  const editingRef = useRef(editing);
  editingRef.current = editing;

  const loadFeeds = async () => {
    const list = await getVideos();
    if (Array.isArray(list)) setFeeds(list);
    return Array.isArray(list) ? list : [];
  };

  const loadRecordings = async () => {
    const list = await getVideoRecordings();
    if (Array.isArray(list)) setRecordings(list);
  };

  // Load on open, then keep fresh while open — feeds also appear server-side
  // without any web mutation (ATAK-shared __video CoT, /Marti/vcm posts), so
  // the fttak:videos-changed bus alone can't cover everything.
  useEffect(() => {
    if (!open) return undefined;
    loadFeeds();
    loadRecordings();
    loadRecState();
    const t = setInterval(() => {
      loadFeeds();
      loadRecordings();
      loadRecState();
    }, 10000);
    return () => clearInterval(t);
  }, [open]);

  // Other surfaces mutate feeds too (context menu delete, roster, admin page).
  useEffect(() => {
    const onChanged = () => loadFeeds();
    window.addEventListener('fttak:videos-changed', onChanged);
    return () => window.removeEventListener('fttak:videos-changed', onChanged);
  }, []);

  // Requests from the context menu / roster, addressed by uid. The feed list
  // may be stale (or the tool never opened), so resolve against a fresh fetch.
  useEffect(() => {
    const onCreateAt = (ev) => {
      const { kind, lat, lon } = ev.detail || {};
      if (kind !== 'video') {
        // Another tool just armed a click-capture mode at this spot — stand
        // down so one map click doesn't feed two tools.
        setPlacing(false);
        return;
      }
      if (!Number.isFinite(lat) || !Number.isFinite(lon)) return;
      setOpen(true);
      setTab('feeds');
      setFeedback(null);
      setEditing({ ...BLANK, lat, lon });
    };
    const onModeArmed = () => setPlacing(false);
    const onWatch = async (ev) => {
      const uid = ev.detail?.uid;
      if (!uid) return;
      const list = await loadFeeds();
      const feed = list.find((f) => f.uid === uid);
      if (!feed) return;
      setOpen(true);
      setTab('feeds');
      openWatch(feed);
    };
    const onEdit = async (ev) => {
      const uid = ev.detail?.uid;
      if (!uid) return;
      const list = await loadFeeds();
      const feed = list.find((f) => f.uid === uid);
      if (!feed) return;
      setOpen(true);
      setTab('feeds');
      setFeedback(null);
      setEditing(toForm(feed));
    };
    // Right-click a video pin → Move: arm the existing "move on map" for that
    // feed (resolved by uid), so the next map click repositions + saves it.
    const onPlace = async (ev) => {
      const uid = ev.detail?.uid;
      if (!uid) return;
      const list = await loadFeeds();
      const feed = list.find((f) => f.uid === uid);
      if (!feed) return;
      setPlaceFeed(feed);
      setPlacing(true);
    };
    window.addEventListener('fttak:create-at', onCreateAt);
    window.addEventListener('fttak:map-mode-armed', onModeArmed);
    window.addEventListener('fttak:video-watch', onWatch);
    window.addEventListener('fttak:video-edit', onEdit);
    window.addEventListener('fttak:video-place', onPlace);
    return () => {
      window.removeEventListener('fttak:create-at', onCreateAt);
      window.removeEventListener('fttak:map-mode-armed', onModeArmed);
      window.removeEventListener('fttak:video-watch', onWatch);
      window.removeEventListener('fttak:video-edit', onEdit);
      window.removeEventListener('fttak:video-place', onPlace);
    };
  }, []);

  // Armed position pick: the next map click lands in the editor form.
  useEffect(() => {
    if (!map) return undefined;
    const onClick = (e) => {
      // Direct "Place on map" from a feed row — position that feed and save,
      // no editor step. (Works for gateway feeds, which start placeless.)
      if (placeFeedRef.current) {
        const f = placeFeedRef.current;
        updateVideo(f.id, toBody({ ...toForm(f), lat: e.lngLat.lat, lon: e.lngLat.lng }))
          .then(() => { loadFeeds(); videosChanged(); });
        setPlaceFeed(null);
        setPlacing(false);
        return;
      }
      if (!placingRef.current || !editingRef.current) return;
      setEditing((f) => (f ? { ...f, lat: e.lngLat.lat, lon: e.lngLat.lng } : f));
      setPlacing(false);
    };
    map.on('click', onClick);
    return () => map.off('click', onClick);
  }, [map]);

  useEffect(() => {
    if (!map || !placing) return undefined;
    const canvas = map.getCanvas();
    const prev = canvas.style.cursor;
    canvas.style.cursor = 'crosshair';
    const onKey = (e) => {
      if (e.key === 'Escape') { setPlacing(false); setPlaceFeed(null); }
    };
    window.addEventListener('keydown', onKey);
    return () => {
      canvas.style.cursor = prev;
      window.removeEventListener('keydown', onKey);
    };
  }, [map, placing]);

  // Channel list for the channel-scoped broadcast (editor action).
  useEffect(() => {
    if (!editing?.id || channels.length > 0) return;
    getChannels().then((list) => {
      if (Array.isArray(list)) setChannels(list.map((c) => c.name ?? c).filter(Boolean));
    });
  }, [editing?.id]);

  const openEditor = (feed) => {
    setFeedback(null);
    setSendChannel('');
    setSendMission('');
    setEditing(feed ? toForm(feed) : { ...BLANK });
  };

  const closeEditor = () => {
    setEditing(null);
    setPlacing(false);
    setFeedback(null);
  };

  const save = async (e) => {
    e.preventDefault();
    if (!editing) return;
    setBusy(true);
    setFeedback(null);
    const body = toBody(editing);
    const res = editing.id
      ? await updateVideo(editing.id, body)
      : await createVideo(body);
    setBusy(false);
    if (res.ok) {
      // Keep editing the saved record so the share actions have an id.
      setEditing(toForm(res.body));
      setFeedback({ ok: true, msg: 'Saved.' });
      loadFeeds();
      videosChanged();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Save failed (HTTP ${res.status || '—'}).` });
    }
  };

  const removeFeed = async (feed) => {
    if (!(await confirm(`Delete video feed ${feed.alias}?`))) return;
    await deleteVideo(feed.id);
    if (editing?.id === feed.id) closeEditor();
    closeWatch(feed.id);
    loadFeeds();
    videosChanged();
  };

  const broadcast = async (channelsList) => {
    if (!editing?.id) return;
    setFeedback(null);
    const res = await sendVideo(editing.id, channelsList?.length ? { channels: channelsList } : {});
    setFeedback(res.ok
      ? { ok: true, msg: channelsList?.length ? `Sent → ${channelsList.join(', ')}` : 'Broadcast to all TAK clients.' }
      : { ok: false, msg: res.body?.error || 'Send failed.' });
  };

  const attachToMission = async () => {
    if (!editing?.id || !sendMission) return;
    setFeedback(null);
    const res = await addVideoToMission(editing.id, sendMission);
    if (res.ok) {
      setFeedback({ ok: true, msg: res.body.added ? `Added → ${res.body.mission}` : `Already in ${res.body.mission}` });
      if (onMissionsChanged) onMissionsChanged();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || 'Mission attach failed.' });
    }
  };

  const locate = (feed) => {
    if (!map || feed.lat == null || feed.lon == null) return;
    map.flyTo({ center: [feed.lon, feed.lat], zoom: Math.max(map.getZoom(), 14), duration: 900 });
  };

  const active = open || editing != null || watchers.length > 0;

  return (
    <>
      <button
        type="button"
        className={`map-rail__tool ${active ? 'map-rail__tool--active' : ''}`}
        onClick={() => {
          if (open) {
            setOpen(false);
            closeEditor();
          } else {
            setOpen(true);
          }
        }}
        title="Video — live feeds, recordings, place cameras on the map"
        aria-label="Video feeds"
      >
        ▶
      </button>

      {placing && <div className="map-rail__hint">Click the map to position the camera · Esc cancels</div>}

      {open && (
        <div className="video-tool__panel">
          <div className="video-tool__head">
            <strong>Video</strong>
            <div className="video-tool__tabs">
              <button
                type="button"
                className={`btn btn--ghost btn--sm ${tab === 'feeds' ? 'video-tool__tab--on' : ''}`}
                onClick={() => setTab('feeds')}
              >
                Feeds ({feeds.length})
              </button>
              <button
                type="button"
                className={`btn btn--ghost btn--sm ${tab === 'recordings' ? 'video-tool__tab--on' : ''}`}
                onClick={() => { setTab('recordings'); loadRecordings(); }}
              >
                Recordings ({recordings.length})
              </button>
            </div>
            <a
              className="btn btn--ghost btn--sm"
              href="/wall"
              target="_blank"
              rel="noopener"
              title="Open the video wall in a new tab"
            >
              ⧉ Wall
            </a>
            <button
              type="button"
              className="btn btn--ghost btn--sm"
              onClick={() => setOpen(false)}
              aria-label="Close"
            >
              ✕
            </button>
          </div>

          {tab === 'feeds' && (
            <div className="video-tool__body">
              {feeds.length === 0 && (
                <div className="video-tool__hint">
                  No video feeds yet. Add one here, or right-click the map →
                  “Place video feed here”.
                </div>
              )}
              {feeds.map((f) => (
                <div
                  key={f.id}
                  className="video-tool__row"
                  onContextMenu={(e) => { e.preventDefault(); setRowMenu({ x: Math.min(e.clientX, window.innerWidth - 200), y: e.clientY, feed: f }); }}
                >
                  <div className="video-tool__rowmain">
                    <span className="video-tool__name" title={feedUrl(f)}>
                      {f.alias}
                      {!f.active && <span className="video-tool__idle"> · idle</span>}
                    </span>
                    <span className="video-tool__meta">
                      {f.protocol.toUpperCase()}
                      {f.lat != null && <> · ⌖ {coord(f.lat, f.lon)}</>}
                    </span>
                  </div>
                  <div className="video-tool__rowactions">
                    <button
                      type="button"
                      className="btn btn--ghost btn--sm"
                      onClick={() => toggleWatch(f)}
                      title={BROWSER_PLAYABLE.has(f.protocol) ? 'Watch' : 'Open player (RTSP plays in ATAK/VLC)'}
                    >
                      ▶
                    </button>
                    {f.lat != null && (
                      <button type="button" className="btn btn--ghost btn--sm" onClick={() => locate(f)} title="Go to on map">
                        ⌖
                      </button>
                    )}
                    <button
                      type="button"
                      className={`btn btn--ghost btn--sm ${placeFeed?.id === f.id ? 'video-tool__tab--on' : ''}`}
                      onClick={() => { setPlaceFeed(f); setPlacing(true); }}
                      title={f.lat != null ? 'Move on map — click the new spot' : 'Place on map — click a spot'}
                    >
                      {placeFeed?.id === f.id ? '◎…' : '◎'}
                    </button>
                    {gatewayPath(f) && (
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        style={isRecording(f) ? { color: '#ff5a5a' } : undefined}
                        onClick={() => toggleRecord(f)}
                        title={recState.all ? 'Recording (all streams)' : isRecording(f) ? 'Stop recording' : 'Record this feed'}
                        disabled={recState.all}
                      >
                        ⏺
                      </button>
                    )}
                    <button type="button" className="btn btn--ghost btn--sm" onClick={() => openEditor(f)} title="Edit">
                      ✎
                    </button>
                  </div>
                </div>
              ))}
              <div className="form-actions" style={{ marginTop: 8 }}>
                <button type="button" className="btn btn--sm" onClick={() => openEditor(null)}>
                  ＋ Add feed
                </button>
              </div>
            </div>
          )}

          {tab === 'recordings' && (
            <div className="video-tool__body">
              {recordings.length === 0 && (
                <div className="video-tool__hint">
                  No recordings on the server. The recorder (e.g. MediaMTX)
                  writes segments into the server's videos/recordings folder.
                </div>
              )}
              {recordings.map((r) => (
                <RecordingRow key={r.path} rec={r} onChanged={loadRecordings} />
              ))}
            </div>
          )}
        </div>
      )}

      {watchers.map((f, i) => (
        <PlayerWindow key={f.id} feed={f} index={i} railOpen={open} onClose={closeWatch} />
      ))}

      {rowMenu && (
        <div className="wall__menu" style={{ left: rowMenu.x, top: rowMenu.y }} onClick={(e) => e.stopPropagation()}>
          <button type="button" onClick={() => { toggleWatch(rowMenu.feed); setRowMenu(null); }}>
            ▶ {watchers.some((w) => w.id === rowMenu.feed.id) ? 'Close player' : 'Watch'}
          </button>
          <button type="button" onClick={() => { setPlaceFeed(rowMenu.feed); setPlacing(true); setRowMenu(null); }}>
            ◎ {rowMenu.feed.lat != null ? 'Move on map' : 'Place on map'}
          </button>
          {rowMenu.feed.lat != null && (
            <button type="button" onClick={() => { locate(rowMenu.feed); setRowMenu(null); }}>⌖ Go to on map</button>
          )}
          {gatewayPath(rowMenu.feed) && (
            <button type="button" disabled={recState.all} onClick={() => { toggleRecord(rowMenu.feed); setRowMenu(null); }}>
              {recState.all ? '⏺ Recording (all)' : isRecording(rowMenu.feed) ? '⏹ Stop recording' : '⏺ Record'}
            </button>
          )}
          <button type="button" onClick={() => { navigator.clipboard?.writeText(feedUrl(rowMenu.feed)); setRowMenu(null); }}>
            ⧉ Copy stream URL
          </button>
          <button type="button" onClick={() => { openEditor(rowMenu.feed); setRowMenu(null); }}>✎ Edit</button>
          <button type="button" onClick={() => { removeFeed(rowMenu.feed); setRowMenu(null); }}>✕ Remove</button>
        </div>
      )}

      {editing && (
        <div className="video-tool__editor">
          <div className="video-tool__head">
            <strong>{editing.id ? `Edit · ${editing.alias || 'feed'}` : 'New video feed'}</strong>
            <button type="button" className="btn btn--ghost btn--sm" onClick={closeEditor} aria-label="Close">
              ✕
            </button>
          </div>
          <form className="form" onSubmit={save}>
            <label className="field">
              <span className="field__label">Alias</span>
              <input
                className="field__input"
                required
                autoFocus={!editing.id}
                value={editing.alias}
                onChange={(e) => setEditing({ ...editing, alias: e.target.value })}
                placeholder="North gate cam"
              />
            </label>
            <div className="video-tool__grid2">
              <label className="field">
                <span className="field__label">Protocol</span>
                <select
                  className="field__input"
                  value={editing.protocol}
                  onChange={(e) => setEditing({ ...editing, protocol: e.target.value })}
                >
                  {PROTOCOLS.map((p) => <option key={p.value} value={p.value}>{p.label}</option>)}
                </select>
              </label>
              <label className="field">
                <span className="field__label">Port</span>
                <input
                  className="field__input"
                  type="number"
                  value={editing.port}
                  onChange={(e) => setEditing({ ...editing, port: e.target.value })}
                />
              </label>
            </div>
            <label className="field">
              <span className="field__label">Address (host/IP — or paste a full URL)</span>
              <input
                className="field__input"
                required
                value={editing.address}
                onChange={(e) => {
                  // A pasted rtsp://host:port/path fans out across the form.
                  const parsed = parseFeedUrl(e.target.value);
                  setEditing(parsed ? { ...editing, ...parsed } : { ...editing, address: e.target.value });
                }}
                placeholder="cam.example.lan or rtsp://host:554/stream"
              />
            </label>
            <label className="field">
              <span className="field__label">Path</span>
              <input
                className="field__input"
                value={editing.path}
                onChange={(e) => setEditing({ ...editing, path: e.target.value })}
                placeholder="cam1"
              />
            </label>

            <div className="field">
              <span className="field__label">Map position</span>
              <div className="video-tool__pos">
                <span className="video-tool__meta">
                  {editing.lat != null ? coord(editing.lat, editing.lon) : 'Not on map'}
                </span>
                <button type="button" className="btn btn--ghost btn--sm" onClick={() => setPlacing(true)}>
                  ⌖ Pick on map
                </button>
                {editing.lat != null && (
                  <button
                    type="button"
                    className="btn btn--ghost btn--sm"
                    onClick={() => setEditing({ ...editing, lat: null, lon: null })}
                  >
                    Clear
                  </button>
                )}
              </div>
            </div>

            <div className="video-tool__grid2">
              <label className="video-tool__check">
                <input
                  type="checkbox"
                  checked={editing.active}
                  onChange={(e) => setEditing({ ...editing, active: e.target.checked })}
                />
                Active (listed to ATAK)
              </label>
              <label className="video-tool__check">
                <input
                  type="checkbox"
                  checked={editing.rtspReliable}
                  onChange={(e) => setEditing({ ...editing, rtspReliable: e.target.checked })}
                />
                RTSP over TCP
              </label>
            </div>

            <details className="video-tool__adv">
              <summary>Advanced</summary>
              <div className="video-tool__grid2" style={{ marginTop: 6 }}>
                <label className="field">
                  <span className="field__label">Rover port</span>
                  <input
                    className="field__input"
                    type="number"
                    value={editing.roverPort}
                    onChange={(e) => setEditing({ ...editing, roverPort: e.target.value })}
                    placeholder="-1"
                  />
                </label>
                <label className="field">
                  <span className="field__label">Timeout (ms)</span>
                  <input
                    className="field__input"
                    type="number"
                    value={editing.networkTimeout}
                    onChange={(e) => setEditing({ ...editing, networkTimeout: e.target.value })}
                  />
                </label>
                <label className="field">
                  <span className="field__label">Buffer (ms)</span>
                  <input
                    className="field__input"
                    type="number"
                    value={editing.bufferTime}
                    onChange={(e) => setEditing({ ...editing, bufferTime: e.target.value })}
                  />
                </label>
              </div>
            </details>

            {feedback && (
              <div className="video-tool__feedback" style={{ color: feedback.ok ? '#35c3b0' : '#ef4444' }}>
                {feedback.msg}
              </div>
            )}

            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy || !editing.alias.trim() || !editing.address.trim()}>
                {busy ? 'Saving…' : editing.id ? 'Save' : 'Create feed'}
              </button>
              <button className="btn btn--ghost" type="button" onClick={closeEditor}>Close</button>
            </div>
          </form>

          {editing.id && (
            <div className="video-tool__share">
              <div className="video-tool__sharehead">Share</div>
              <div className="form-actions">
                <button type="button" className="btn btn--sm" onClick={() => broadcast(null)}>
                  ⇡ Broadcast to ATAK
                </button>
              </div>
              <div className="video-tool__pos">
                <select
                  className="field__input"
                  value={sendChannel}
                  onChange={(e) => setSendChannel(e.target.value)}
                  aria-label="Channel"
                >
                  <option value="">Channel…</option>
                  {channels.map((c) => <option key={c} value={c}>{c}</option>)}
                </select>
                <button
                  type="button"
                  className="btn btn--ghost btn--sm"
                  disabled={!sendChannel}
                  onClick={() => broadcast([sendChannel])}
                >
                  Send
                </button>
              </div>
              <div className="video-tool__pos">
                <select
                  className="field__input"
                  value={sendMission}
                  onChange={(e) => setSendMission(e.target.value)}
                  aria-label="Mission"
                >
                  <option value="">Mission…</option>
                  {(missionNames ?? []).map((n) => <option key={n} value={n}>{n}</option>)}
                </select>
                <button
                  type="button"
                  className="btn btn--ghost btn--sm"
                  disabled={!sendMission}
                  onClick={attachToMission}
                >
                  Add
                </button>
              </div>
              <div className="form-actions" style={{ marginTop: 6 }}>
                <button
                  type="button"
                  className="btn btn--ghost btn--sm"
                  style={{ color: '#ef4444' }}
                  onClick={() => removeFeed(editing)}
                >
                  Delete feed
                </button>
              </div>
            </div>
          )}
        </div>
      )}
    </>
  );
}
