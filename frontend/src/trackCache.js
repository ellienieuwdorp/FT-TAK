// Client-side CoT frame cache: dense live-only feeds (AIS/ADS-B are not written
// to the server's CoT store) refill a reloaded page only as the live stream
// re-emits them — with thousands of tracks that reads as a slow, piecemeal
// reload. Persist the latest frame per uid to localStorage on a timer and seed
// the board from it at boot: one synchronous Map build → one map reconcile,
// instead of thousands of trickling live updates.
//
// Safety: entries older than MAX_AGE_MS are dropped at load (a cached vessel
// must not outlive the feed's own staleness), and the cache is capped by
// byte-size — if the board outgrows the budget the save is skipped rather than
// blowing the localStorage quota.

// v2: v1 cached frames saved before the fticon migration lacked `icon` and
// re-rendered as 2525 squares BEHIND the live glyph pins (the "dot/square still
// showing" duplicates). Bumping the key discards every stale v1 entry once.
// v3: v2 frames predate the course/speed fields — they would render 3D models
// pointing north until the feed re-emits, so discard them the same way.
const KEY = 'fttak.trackcache.v3';
const MAX_AGE_MS = 15 * 60 * 1000; // > AIS default stale (10 min); old frames drop
const MAX_BYTES = 3_500_000; // stay well inside the ~5MB localStorage quota
export const SAVE_INTERVAL_MS = 15_000;

/** Frames cached by a previous session, stale ones dropped. */
export function loadCachedFrames() {
  try {
    const raw = localStorage.getItem(KEY);
    if (!raw) return [];
    const { at, frames } = JSON.parse(raw);
    if (!Array.isArray(frames)) return [];
    // The whole cache expires together (at = save time) AND each frame's own
    // time is checked, so a long-closed tab never resurrects a dead fleet.
    if (!at || Date.now() - at > MAX_AGE_MS) return [];
    const cutoff = Date.now() - MAX_AGE_MS;
    return frames.filter((f) => {
      if (!f?.uid) return false;
      // Legacy feed frame (has a feed colour but predates the icon field):
      // rendering it would duplicate the live glyph pin as a 2525 square.
      if (f.iconColor && !f.icon) return false;
      const t = Date.parse(f.time);
      return !Number.isNaN(t) && t >= cutoff;
    });
  } catch {
    return [];
  }
}

/** Persist the latest frame set (Map<uid, frame> or frame[]). Best-effort. */
export function saveCachedFrames(cotMap) {
  try {
    const frames = Array.isArray(cotMap) ? cotMap : [...cotMap.values()];
    if (frames.length === 0) return;
    const payload = JSON.stringify({ at: Date.now(), frames });
    if (payload.length > MAX_BYTES) return; // over budget — skip, don't throw
    localStorage.setItem(KEY, payload);
  } catch {
    /* quota or serialization issue — cache is an optimisation, never fatal */
  }
}
