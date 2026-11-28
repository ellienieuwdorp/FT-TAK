// Feed icon glyphs (AIS/ADS-B 'Map icon' setting), shared by the map markers and
// the roster so a vessel/aircraft looks the same in both. Inline SVG (not emoji)
// so it renders identically everywhere and tints to the pin colour via
// fill: currentColor. 'dot' and 'symbol' are handled by the callers (plain dot /
// MIL-STD-2525), so they are deliberately absent here.
export const FEED_SVG = {
  vessel:
    '<svg viewBox="0 0 24 24" width="18" height="18" fill="currentColor"><path d="M20 21c-1.39 0-2.78-.47-4-1.32-2.44 1.71-5.56 1.71-8 0C6.78 20.53 5.39 21 4 21H2v2h2c1.38 0 2.74-.35 4-.99 2.52 1.29 5.48 1.29 8 0 1.26.65 2.62.99 4 .99h2v-2h-2zM3.95 19H4c1.6 0 3.02-.88 4-2 .98 1.12 2.4 2 4 2s3.02-.88 4-2c.98 1.12 2.4 2 4 2h.05l1.89-6.68c.08-.26.06-.54-.06-.78s-.34-.42-.6-.5L20 10.62V6c0-1.1-.9-2-2-2h-3V1H9v3H6c-1.1 0-2 .9-2 2v4.62l-1.29.42c-.26.08-.48.26-.6.5s-.15.52-.06.78L3.95 19zM6 6h12v3.97L12 8 6 9.97V6z"/></svg>',
  aircraft:
    '<svg viewBox="0 0 24 24" width="18" height="18" fill="currentColor"><path d="M21 16v-2l-8-5V3.5c0-.83-.67-1.5-1.5-1.5S10 2.67 10 3.5V9l-8 5v2l8-2.5V19l-2 1.5V22l3.5-1 3.5 1v-1.5L13 19v-5.5l8 2.5z"/></svg>',
};

/** The inline SVG for a feed icon name, or null if it isn't a glyph icon. */
export function feedGlyph(icon) {
  return icon && FEED_SVG[icon] ? FEED_SVG[icon] : null;
}
