# Operator Map Guide

> Operator map — the full-bleed tactical map at `/`

The operator map is the live situational picture: tracks, members, markers,
shapes and missions over a real basemap, with a left **tool rail**, a right
**roster**, a bottom **GeoChat/comms** panel, and a search bar up top. This
guide covers the map-only capabilities that live nowhere else — the 2D/3D/3D+
view modes, basemaps and offline terrain, draped overlays, map search, and the
GeoChat niceties. Admin-backed tools (Map Studio, Offline Maps, Video, CoT
Gateways) have their own pages; this guide points you at them.

![Operator map](./screenshots/operator-map.png)

## What you can do

- **Switch 2D / 3D / 3D+** from the map's top-right control group — flat,
  terrain-draped, or terrain plus instanced 3D models for air and sea tracks.
- **Pick a basemap** — Street, Dark, Satellite, or the built-in **Topo** — and,
  as an admin, **save terrain offline** by dragging a box.
- **Extrude 3D Buildings** from Map Studio packages (auto-on in 3D).
- **Drape image overlays** (imported KMZ GroundOverlays / GRGs) onto the 3D
  terrain surface.
- **Search** the map bar for an on-map object, a lat/lon, or a place/address.
- **Chat** in GeoChat with `@mention` autocomplete, inline coordinate fly-to
  buttons, and shared routes drawn on the map.
- **Build a DTED elevation package** (admin) by dragging an elevation box.
- Jump out to the **Offline Maps composer**, **Map Studio**, **CoT Gateways**
  and **Video** tools from the rail.

## View modes — 2D / 3D / 3D+

A three-segment **2D / 3D / 3D+** toggle sits in the top-right control group
(the same cluster as the basemap switcher). The mode persists with the saved
camera view; its default comes from **Map Settings** (the ⚙ rail icon →
*Default view mode*). The **Layers** panel mirrors the same toggles under
**Terrain**.

- **2D** — flat map, terrain off, markers and tracks animate on a plane.
- **3D** — the basemap is draped over the real elevation model (a terrarium DEM,
  exaggeration ×1.4) and the camera tilts to ~60° so relief reads. Tracks and
  markers stay as normal pins/dots, just tilted.
- **3D+** — terrain **plus** instanced 3D models: **aircraft and vessel tracks**
  render as meshes instead of flat pins. Aircraft carry a vertical **altitude
  stem** down to the ground point so their height reads at a glance; vessels sit
  on the surface with no stem. EUD members and generic markers deliberately stay
  flat pins, and CasEvac / alert / emergency pins always stay pins. Models are
  budget-capped — when there are more tracks than the budget, the nearest to the
  camera keep their mesh and the rest demote to GPU dots.

![3D air tracks](./screenshots/tac-map-air.png)

3D and 3D+ both keep terrain on; dropping to 2D turns it off. Models only draw
once their `.glb` assets have loaded and above the low-zoom detail threshold.

## Basemaps & offline terrain

The basemap switcher offers four built-ins; your choice persists per browser,
and a server-wide default is set in **Map Settings**:

- **Street** (OSM), **Dark** (OSM, dimmed), **Satellite** (Esri imagery), and
  **Topo** — Esri World Topographic (contours, shaded relief, place labels).

All basemap and terrain tiles are fetched through the server's caching tile
proxy (`/api/tiles/<source>/…`), so repeat views and offline packaging reuse one
cache. Any basemap pairs with 3D terrain; Satellite and Topo read especially
well draped over relief.

### Save terrain offline (admin)

In the **Layers** panel, under **Terrain**, admins get **⤓ Save terrain offline
— drag a box**. Click it, drag a rectangle over the area, and a **Download
Offline Map** dialog opens pre-set to the terrain DEM source (`terrarium`): pick
the zoom range, see the server's tile/size estimate, and queue it. The job runs
server-side, lands in **Admin → Offline Maps**, and once finished appears back
here under **Layers → Offline maps** (and is packageable for ATAK exactly like a
satellite/topo area). This primes the elevation tiles so 3D terrain works with
no connectivity.

There's a second, automatic source of offline relief: any **DTED elevation**
built in **Admin → Elevation** (or by dragging an elevation box here) also backs
the 3D terrain. Terrarium is preferred when reachable, but on a terrarium miss —
offline, or a gap — the map draws relief from your DTED wherever it covers the
view. So building elevation for an AO gives you working 3D terrain there even if
you never pre-saved the terrarium tiles.

## 3D Buildings

With at least one **Map Studio** vector package built, the **Layers** panel
shows a **3D Buildings** group. In **AUTO** (the default) buildings switch on in
3D/3D+ and follow the area you are viewing, auto-selecting the package(s) whose
bounds cover the viewport; tick individual packages to drop into **MANUAL** and
pin a set as you pan. Buildings are extruded footprints and only read as 3D with
the camera tilted, from about zoom 13 up.

See **[3D Buildings & 3D map modes](./3d-buildings.md)** for the full behaviour
(the z13 gate, heights, AUTO vs MANUAL). With no package built there is nothing
to extrude — build one in Map Studio (the 🗺 rail tool) first.

## Image overlays

Imported KMZ **GroundOverlays** (and ATAK GRG `gx:LatLonQuad` exports) appear as
toggleable **image overlays** in the **Layers** panel. Each overlay is warped
server-side into XYZ raster tiles, which MapLibre then **drapes onto the DEM** —
so in 3D/3D+ the image follows the terrain surface instead of floating on a flat
sea-level plane. Per-overlay **visibility** and **opacity** are stored
server-side and shared by every operator (unlike the per-browser basemap/source
prefs). Overlays honour KML rotation and their exact quad corners. You can also
manage them from the roster's **OVERLAYS** tab and from mission rows.

## Map search

The search bar (top-left of the map) takes three kinds of input:

- **On-map objects** — as you type, matching **members and markers** already on
  the net list instantly (no network call); click one to fly to it.
- **Coordinates** — `52.3779, 11.8214` (or space-separated, with optional
  `N/S/E/W`) flies there immediately and drops a teal pin until cleared.
- **Place / address** — anything else is forward-geocoded through the server's
  OSM Nominatim proxy; pick a candidate from the dropdown to fly there and pin
  it.

## GeoChat — mentions & routes

The bottom **comms** panel's **chat** tab is live GeoChat — messages fan out to
every connected client, and you can DM a single member (via the roster's **Chat**
action or the recipient selector).

- **@mentions** — type `@` for autocomplete over the assistant (**Claude**) plus
  every connected callsign; Tab/Enter completes the highlighted name. Mentions
  render highlighted in the message so you can see at a glance who a message is
  aimed at.
- **Inline coordinates & routes** — coordinate pairs inside a message (the shape
  the Claude assistant and geocode answers use) become **◎ fly-to buttons**; a
  route or set of waypoints shared in chat renders as tappable points you can
  jump to on the map. Routes drawn as CoT shapes (`b-m-r-*`) render as open
  polylines, not force-closed polygons.

## DTED / elevation box tool (admin)

The **⛰ Elevation** rail tool (admin only — the backend is admin-gated) builds a
**DTED** elevation data package for devices. Open it, choose **Draw area on
map**, then **press one corner and drag** to the opposite corner (map panning is
suspended while armed; Esc cancels). On release a panel shows the bbox, tile
count and estimated size; pick the **DTED level** (0/1/2 from Copernicus
GLO-30), a package name, and optional RBAC groups, then **Build package**.
Progress polls live; a finished job lands on **Data Packages** and syncs to
devices. The roster's **Tools** tab can arm the same draw remotely.

(This is distinct from *Save terrain offline* above: the elevation tool makes a
device-facing DTED package; Save terrain offline caches the web map's 3D DEM
tiles for an area.)

## Other rail tools

- **Offline Maps composer** — the Layers *Download new area* / composer flow
  queues basemap or terrain MBTiles for an area; manage and package them in
  **[Admin → Offline Maps](./admin/offline-maps.md)**.
- **Map Studio** (🗺) — generate and package vector maps (the source of 3D
  Buildings); opens in the roster. See **[Admin → Map Studio](./admin/map-studio.md)**.
- **CoT Gateways** — bridged sources (e.g. Meshtastic) show as tower markers on
  the map and in the operator top-right panel; placement is armed from the
  roster. See **[CoT Gateways](./cot-gateway.md)**.
- **Video** (rail) — play RTSP/HLS feeds, drop geolocated feed markers, and build
  a video wall. See **[Admin → Video Streams](./admin/video-streams.md)**.

## API

The map uses these endpoints (operator session unless noted):

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/tiles/{source}/{z}/{x}/{y}` | Cached basemap / overlay / terrain tiles — built-in aliases (`osm`, `esri`, `topo`, `terrarium` DEM) and stored map sources. Public (no auth) so tiles cache cleanly. |
| GET | `/api/geocode?q=&limit=` | Forward-geocode a place name or address via the server's OSM Nominatim proxy. |
| GET | `/api/offlinemaps/layers` | Finished offline MBTiles usable as map layers. |
| POST | `/api/offlinemaps/compose/estimate` | Tile/DTED count and size estimate for a drawn area + chosen layers. **Admin.** |
| POST | `/api/offlinemaps/compose` | Queue an area download — tiles, DTED, 3D buildings and overlays, same composer as Admin → Offline Maps. **Admin.** |
| GET | `/api/elevation/jobs` | DTED build-job progress. **Admin.** |
| POST | `/api/elevation/package` | Build a DTED package from a drawn box (`level`, bbox, `groups`). **Admin.** |
| GET | `/api/overlays` | Imported image overlays (KMZ GroundOverlays / GRGs). |
| GET | `/api/overlays/{id}/tiles/{z}/{x}/{y}.png` | Server-warped overlay tiles, draped on the DEM in 3D. |
| PUT | `/api/overlays/{id}` | Patch an overlay (`name?`, `opacityPct?`, `enabled?`) — shared server-side. |
| DELETE | `/api/overlays/{id}` | Remove an image overlay. |
| GET | `/api/chat` | Recent GeoChat history (`b-t-f` CoT). |
| POST | `/api/chat` | Send a GeoChat message; optional `to` / `toUid` makes it a direct message. |

Everything under `/api` requires an authenticated session except the tile proxy
(`/api/tiles/`), which is public. Offline-map and elevation endpoints require the
`administrator` role; non-admins get 403.

## Related

- [3D Buildings & 3D map modes](./3d-buildings.md) — the view modes and the Map Studio buildings overlay in depth.
- [CoT Gateways](./cot-gateway.md) — bridged sources (Meshtastic, …) and their map markers.
- [Offline Maps](./admin/offline-maps.md) — where queued area/terrain downloads are built and packaged.
- [Map Studio](./admin/map-studio.md) — build the vector packages that feed 3D Buildings.
- [Video Streams](./admin/video-streams.md) — the feeds the map's Video tool plays.
