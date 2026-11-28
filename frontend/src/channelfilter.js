// Operator-view channel visibility — which CoT channels are hidden on the map.
// Persisted per browser under fttak.channels.hidden. Mirrors settings.js: a
// tiny external store so App (which computes hidden uids) and the ChannelFilter
// control both read/react to the same set live.

import { useEffect, useState } from 'react';

const KEY = 'fttak.channels.hidden';

/** Pseudo-channel for frames that carry no channel (default __ANON__ lane). */
export const UNASSIGNED = '__UNASSIGNED__';

function load() {
  try {
    const v = JSON.parse(localStorage.getItem(KEY));
    return Array.isArray(v) ? v.filter((n) => typeof n === 'string') : [];
  } catch {
    return [];
  }
}

let hidden = load();
const listeners = new Set();

export function getHiddenChannels() {
  return hidden;
}

export function toggleChannel(name) {
  setHiddenChannels(hidden.includes(name) ? hidden.filter((n) => n !== name) : [...hidden, name]);
}

/** Replace the hidden set wholesale — "show only X" / "show all" bulk actions. */
export function setHiddenChannels(names) {
  hidden = [...new Set(names.filter((n) => typeof n === 'string'))];
  try {
    localStorage.setItem(KEY, JSON.stringify(hidden));
  } catch {
    /* storage unavailable — session-local */
  }
  for (const fn of listeners) fn(hidden);
}

/** Live hook — re-renders on any toggleChannel(). */
export function useHiddenChannels() {
  const [h, setH] = useState(hidden);
  useEffect(() => {
    listeners.add(setH);
    setH(hidden);
    return () => listeners.delete(setH);
  }, []);
  return h;
}
