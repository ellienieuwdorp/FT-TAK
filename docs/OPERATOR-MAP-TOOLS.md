# Operator map tools — design record

The conventions every tool on the operator map (`TakMap.jsx`) follows, so they
look and behave as one system. Match these when adding a tool.

## 1. The map rail (left)

A vertical icon strip pinned to the left edge: `.map-rail` (56px wide,
`position: absolute; left:0; top:0`). Every tool contributes **one button**:

```jsx
<button className={`map-rail__tool ${open ? 'map-rail__tool--active' : ''}`}
        onClick={toggle} title="<Tool> — <what it does>" aria-label="<Tool>">
  <icon glyph />
</button>
```

Groups are separated by `<div className="map-rail__sep" />`. The active tool's
button carries `map-rail__tool--active`.

## 2. Tool panels — full-height side sheets

A tool's panel is a **full-height sheet beside the rail**, NOT a floating box.
The canonical example is the Layers panel:

```css
.layers-panel {
  position: absolute; left: 56px; top: 0; bottom: 0;   /* flush to the rail */
  z-index: 17; width: 292px; overflow: auto; padding: 16px;
  background: var(--surface-float); border-right: 1px solid var(--border-panel);
  box-shadow: 12px 0 34px rgba(0,0,0,.45);
}
```

- **Left-anchored** sheet: `left: 56px` (just right of the rail), `border-right`,
  shadow to the right (`12px 0 …`).
- **Right-anchored** sheet: `right: 0`, `border-left`, shadow to the left
  (`-12px 0 …`). Use the right side for tools the operator keeps open while
  working the map (Map Studio).
- Panels are rendered as **siblings of the rail inside the map container** (or
  `position: fixed` so the offset resolves against the viewport, not the 56px
  rail — a panel placed *inside* the rail with `position:absolute` mis-resolves
  its offsets and lands off-screen; this bit the video editor and Map Studio).
- Header: `.layers-panel__head` (title + a `✕` close button). Sub-labels:
  uppercase, letter-spaced, `--ink-muted` (`.layers-grp__label` style).

## 3. Rows + right-click

List rows use the shared row idiom (mono primary, muted secondary, inline
action buttons). Rows that carry actions ALSO expose a **right-click context
menu** — the same pattern as the Video tool and the video wall:

```jsx
<div onContextMenu={(e) => { e.preventDefault(); setMenu({ x, y, item }); }}>…</div>
{menu && <div className="wall__menu" style={{ left: menu.x, top: menu.y }}>…actions…</div>}
```

Reuse `.wall__menu` (fixed, dark, bordered, one `<button>` per action). Close it
on any window click.

## 4. State + data

- Tools own their `open` state and poll their own data while open (interval,
  cleared on close). They attach to `map` only when it is style-loaded
  (`styleLoaded ? mapRef.current : null`) — never before, or map calls throw.
- Admin-only backends are gated server-side; a tool surfaced to all operators
  must call an operator-authed endpoint.

## 5. Checklist for a new tool

- [ ] One rail button (`map-rail__tool`), active state, title + aria-label.
- [ ] A full-height side sheet (left or right), header with close, `--surface-float`.
- [ ] Positioned so offsets resolve against the viewport, not the rail.
- [ ] Row actions + a right-click context menu (`.wall__menu`).
- [ ] Polls only while open; attaches to the map only when style-loaded.
