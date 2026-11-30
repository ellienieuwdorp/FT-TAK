# 3D Buildings & 3D map modes

The operator map (`TakMap.jsx`) can render real terrain and extruded buildings.
This note covers the **2D / 3D / 3D+** view modes and the **3D Buildings**
overlay that rides on top of them.

## View modes — 2D / 3D / 3D+

A three-segment selector sits in the map's top-right control group:

- **2D** — flat map, no terrain.
- **3D** — real terrain: the basemap is draped over the elevation model and the
  camera tilts to ~60° so relief reads.
- **3D+** — terrain *and* instanced 3D models: aircraft, vessels, EUD members
  and markers render as 3D objects instead of flat pins.

The mode persists with the saved camera view, and a default can be set in **Map
Settings** (the ⚙ panel: *Default view mode*). 3D and 3D+ both keep terrain on;
dropping to 2D turns it off.

## 3D Buildings overlay

3D Buildings extrudes building footprints from **Map Studio** packages, and
combines with any view mode (though it only reads as 3D when the camera is
tilted — i.e. in 3D or 3D+). Buildings come **only** from vector packages built
in [Map Studio](./admin/map-studio.md); with no package built for the area there
is nothing to extrude.

Turn it on in the operator map's **Layers** panel, under **3D Buildings**:

- **Checkbox** — toggle the overlay on/off.
- **AUTO / MANUAL** — in **AUTO** (the default) buildings switch on in 3D/3D+ and
  follow the area you're viewing, auto-selecting the package(s) whose bounds
  cover the viewport. Tick one or more packages to drop into **MANUAL**, where
  your chosen set stays put as you pan; hit **AUTO** to hand control back.
- With more than one package built, a package picker lists them. Tick packages
  individually to combine them, or use the **Select all / Clear all** control to
  show every package's buildings at once (or none). An **in view** tag flags the
  packages covering the current viewport.
- **Survives a reload** — your choice (on/off, the selected package set, and
  AUTO/MANUAL) is saved with the view. On a hard refresh the overlay re-asserts
  itself once the map style re-settles (it re-adds on the style's `styledata`
  event rather than racing the initial load), so a reload brings the same
  buildings back instead of dropping them.

If no packages exist, the panel points you to build one in Map Studio (the 🗺
map-rail tool) first.

### The z13 gate

Buildings are drawn by a `fill-extrusion` layer gated to **zoom 13 and up**.
OpenMapTiles (and therefore Planetiler) only carries building geometry from
about z13, and a tilted 3D view's centre zoom often reads ~13 — so the overlay
is empty until you zoom in to roughly street level, by design. Heights come from
each building's `render_height` (with a sensible fallback for the many OSM
buildings that carry no height tag).

## Related

- [Map Studio](./admin/map-studio.md) — build the vector packages that feed 3D Buildings.
- [Operator map tools](./OPERATOR-MAP-TOOLS.md) — the map rail, panels, and the Studio tab conventions.
