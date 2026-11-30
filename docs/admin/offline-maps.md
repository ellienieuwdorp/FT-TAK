# Offline Maps

> Admin console → **Offline Maps** — `/admin/offlinemaps`

Build one combined map package for a **single area**, then hand it to the field.
Pick one bounding box, tick which **layers** to include — base tiles, DTED
elevation, 3D buildings, image overlays — and the server runs each layer over
that one box and bundles every produced artifact into **one ATAK data package**.
EUDs — *end-user devices*, the ATAK/iTAK phones and tablets — pull the whole
area in a single sync. Reach for this page before taking a deployment somewhere
disconnected.

![Offline Maps](../screenshots/admin/offline-maps.png)

## What you can do

- **Compose one package for an area** — name it, enter a WGS84 bounding box
  (SW + NE corners), then tick the layers you want. The server validates each
  layer against the box and bundles the results into a single data package.
- **Pick the layers to include:**
  - **Base map tiles** — a tile source + zoom range, written to a standard
    `.mbtiles` file (single-file SQLite tile archive).
  - **DTED elevation** — Copernicus GLO-30 resampled to **DTED0/1/2** for
    terrain and line-of-sight in ATAK.
  - **3D buildings** — bundle a Map Studio **3D-buildings package**'s extruded
    building-footprint KML as a ground overlay, layering on top of the base map
    instead of replacing it. Disabled until you build one in Map Studio
    (Output: "3D buildings package" — a plain vector package won't show up here).
  - **Image overlays** — imported KMZ GroundOverlays / GRGs, re-emitted as KMZ.
    Disabled until you import one.
- **Estimate first** — tile count and approximate size (≈15 KB/tile) plus the
  DTED tile count for the current form, with a warning when either exceeds its
  cap (**250,000 tiles**, **24 DTED tiles**).
- **See exactly what's inside** — each build shows a row of **content chips**,
  one per layer (e.g. `Tiles z10–14`, `DTED2`, `Buildings`, an overlay name):
  green = in the package, amber = still building, red = failed, grey = pending.
  The same summary rides along as the package manifest's remarks.
- **Choose delivery** — build only (shows on Data Packages), publish as a data
  package, or add to an existing mission, all chosen up front.
- **Route by channel** — scope the combined package to RBAC groups so only the
  right devices receive it (see [Delivery and channel routing](#delivery-and-channel-routing)).
- **Watch progress live** — the table polls every 3 s while anything is queued
  or running (percent for the tiles layer, a stage label like `DTED 3/8` or
  `packaging`). Queued or running builds can be **cancelled**.
- **Import an existing `.mbtiles`** — upload one (up to 4 GB) instead of
  building; it is verified as readable MBTiles and appears as a finished map,
  selectable as a layer on the operator map.
- **Download / publish / attach / delete** — grab the base-tiles `.mbtiles`,
  (re)publish the build as a data package, add it to a mission, or delete the
  build (any data package already published from it stays).

## Choosing layers

At least one layer must be ticked. A build runs its layers in order — tiles →
DTED → buildings → overlays — and each records its **own** status, so a partial
failure never sinks the whole build: the content label reflects only what
actually made it in.

- **Base tiles** fetch each tile once and write them to the build's `.mbtiles`
  (the same file the operator-map layer and the `.mbtiles` download use).
- **DTED** re-resolves the Copernicus DEM cache-first and converts it to DTED
  cells over the box.
- **3D buildings** extracts the extruded-footprint KML overlay from the chosen
  Map Studio 3D-buildings package — not the package's raw data — so ATAK
  imports it as a genuine ground overlay over the base map, rather than a
  second, competing map source.
- **Image overlays** rebuilds each imported overlay as a KMZ GroundOverlay
  (`gx:LatLonQuad` for GRGs with explicit corners, otherwise a rotated
  `LatLonBox`; opacity maps to the KML colour alpha).

### How a build runs

One build runs at a time. The base-tiles layer is fetched politely — 4-way
parallelism, an identifying User-Agent — and the server's web tile cache is
consulted first and primed on the way through, so the admin console and operator
web map keep their basemap offline too. Progress is persisted: a build
interrupted by a restart re-queues automatically, and re-runs cheaply because
most tiles are already cached. Mind the tile provider's terms of use: keep areas
and zoom levels modest.

Any build that includes a **non-tiles** layer (DTED, buildings, overlays)
assembles the combined data package automatically on completion, because those
artifacts only reach a device inside a package. A **tiles-only** build keeps the
old opt-in flow — download the `.mbtiles` or publish it when you choose.

Available map sources (and their max zoom) come from the same source list the
web map uses — see [Map Sources](./map-sources.md).

## Delivery and channel routing

Choose what happens when the build finishes:

- **Build only** — the package appears on the Data Packages list for manual use.
- **Publish as a data package** — devices fetch it over the normal package sync.
- **Add to a mission** — publishes the package (if needed), records an
  `ADD_CONTENT` change on the mission and pushes the mission-change CoT, so
  subscribed EUDs pull it over sync.

The combined package is a **mission data package** (`MANIFEST/manifest.xml` with
one `<Content>` per artifact — `imagery/*.mbtiles`, DTED cells, a 3D-buildings
`overlays/*.kml`, image-overlay `overlays/*.kmz`), the same shape ATAK itself
exports.

**Channel routing (RBAC).** Scope the package to one or more **groups**
(channels/teams) in the build form — leave it empty for public (visible to every
device). On sync, a device only receives packages it is entitled to: the server
resolves the **device identity from its mTLS client-certificate CN** (falling
back to the enrolled EUD's `clientUid`), matches that user's group memberships
against the package's assigned groups, and serves the package only when they
share a group or the package is public. Cert-based identity is how channel
scoping is enforced on export — see [Access Control](./access-control.md).

## API

The composer endpoints:

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/offlinemaps` | List builds, available tile sources and the caps (tiles, DTED) |
| POST | `/api/offlinemaps/compose/estimate` | Tile + DTED counts and approximate MB for a bbox and chosen layers |
| POST | `/api/offlinemaps/compose` | Validate and queue a combined multi-layer build |
| POST | `/api/offlinemaps/upload` | Import an uploaded `.mbtiles` (multipart `file`) |
| POST | `/api/offlinemaps/{id}/cancel` | Cancel a queued or running build |
| POST | `/api/offlinemaps/{id}/package` | Publish a finished build as a data package |
| POST | `/api/offlinemaps/{id}/mission` | Attach the build's package to an existing mission |
| GET | `/api/offlinemaps/{id}/file` | Download the base-tiles `.mbtiles` |
| DELETE | `/api/offlinemaps/{id}` | Delete a build and its artifacts |

The legacy single-source routes `POST /api/offlinemaps` and
`POST /api/offlinemaps/estimate` remain as a tiles-only shim (one base-tiles
layer) so older callers and the Map Studio prefill keep working.

All endpoints above require the **administrator** role (each handler checks the
authenticated token and returns 403 otherwise; the auth middleware additionally
blocks non-admin writes under `/api/offlinemaps`). Two sibling routes —
`GET /api/offlinemaps/layers` and `GET /api/offlinemaps/{id}/tiles/{z}/{x}/{y}` —
serve finished maps as layers to the operator map and are available to any
authenticated user.

## Related

- [Map Sources](./map-sources.md) — the tile sources offered for the base-tiles layer
- [Elevation](./elevation.md) — the DTED terrain data bundled as a layer here
- [Map Studio](./map-studio.md) — where 3D-buildings packages are built (Output: "3D buildings package")
- [Data Packages](./data-packages.md) — where published offline packages land
- [Missions](./missions.md) — attach a finished package to a mission
- [Access Control](./access-control.md) — the groups/channels that scope a package on export
