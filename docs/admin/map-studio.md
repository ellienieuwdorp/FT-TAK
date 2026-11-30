# Map Studio

> Admin console → **Map Studio** — `/admin/mapstudio`

![Map Studio](../screenshots/admin/map-studio.png)

FT-TAK's built-in tile studio: build a custom **vector map tile package** for an
area, served straight from the server. Pick a **Geofabrik region** (a place name
like `netherlands` or `europe/netherlands`) or a **bounds box**
(`minLon,minLat,maxLon,maxLat`), and the **mapbuilder sidecar** (Planetiler)
generates the tiles in the background. The output drives the operator web map's
**3D Buildings** overlay — the packages carry building footprints with heights
for client-side 3D extrusion. Reach for this page to light up 3D buildings for
an area of operations, or to stage an offline basemap.

## What you can do

- **Queue a build** — give the map a name, choose a **Geofabrik region** or a
  **bounds box**, set a min/max zoom (min clamped 0–14, max clamped 1–15), and
  hit **Build map**. The job is validated (name required; region or bounds
  required) and handed to the sidecar.
- **Watch progress live** — the Builds list polls every 4 s; a running job's
  status is refreshed every few seconds with its working-set size and the last
  Planetiler log line, so you can see it is alive and advancing. State chips:
  `queued`, `running`, `done`, `failed`.
- **Cancel or remove a build** — the `✕` on a job cancels it if it is still
  running or clears a finished/failed record.
- **Manage packages** — finished builds appear under **Streaming packages**
  (name, size, data/ATAK badges). Open the **tiles** link to fetch a real sample
  tile, or delete a package you no longer need.
- **Deliver a package to ATAK** — on a built vector package, **to ATAK (3D)**
  shows a **QR** / `tak://` import link that streams it to the device as 3D
  buildings; **To data package** registers it as a [Data Package](./data-packages.md);
  **Add to mission** pushes it to an existing mission over sync. See
  [Deliver a package to ATAK](#deliver-a-package-to-atak).
- **Lock tiles to your devices** — set a **tile-access token** (*Tile security*)
  so the Map Studio tile and ATAK-descriptor routes only answer requests that
  carry it; empty = open. See [Tile security](#tile-security-access-token).
- **Make an ATAK map** — in **Bounds box** mode, **Make ATAK map** hands the
  area to [Offline Maps](./offline-maps.md), which builds a **raster** `.mbtiles`
  that ATAK actually imports. Map Studio's own output is **vector** (web-only);
  ATAK basemaps are raster, so this is the path to a packageable ATAK basemap.
- **Build a 3D buildings package for ATAK** — set **Output** to *3D buildings
  package* to produce a downloadable 3D Tiles + footprint-overlay data package
  for the area (see [3D buildings packages](#3d-buildings-packages-for-atak)).
- **Build from the operator map too** — the same studio is on the operator map
  (the 🗺 map-rail tool / roster **Studio** tab), where you can draw the bounds
  box on the map or grab the current view. See [Operator map tools](../OPERATOR-MAP-TOOLS.md).

## How a build works

Builds run on the **mapbuilder sidecar** container (Planetiler) over a
file-backed job queue on the shared map-data volume. The console writes each job
to `{DataDir}/mapbuilder/jobs` as a `<id>.json` request plus a `<id>.status`
file; the sidecar picks it up, renames the request to `.json.processing` while
it runs, logs to `<id>.log`, and emits the finished archive to
`{DataDir}/mapbuilder/packages/<name>.mbtiles`.

To keep tiles small and fast, the sidecar builds **only** the OpenMapTiles
`building` layer (`--only_layers=building`) — footprints plus `render_height` —
which is all the 3D Buildings overlay needs and shrinks each tile roughly 10×.
Building data only exists at high zoom (≈z13+), so low-zoom tiles are empty by
design. Builds run **one at a time**; extras wait as `queued`. Downloaded OSM
extracts are cached, so repeated or overlapping areas rebuild quickly, and a job
interrupted by a restart is **requeued and resumes automatically**. Large
regions take minutes and need disk and RAM (sidecar heap set via
`MAPBUILDER_XMX`, default 2 GB).

Generated packages are served as vector tiles at
`/api/mapstudio/tiles/{name}/{z}/{x}/{y}.pbf` — the operator map adds each as a
`fill-extrusion` layer for 3D Buildings. See [3D Buildings](../3d-buildings.md).

## 3D buildings packages (for ATAK)

Set the build **Output** to **3D buildings package** (API `format: "3dbuildings"`)
to produce a downloadable **data package** of the area's buildings for TAK
clients — built by the same sidecar. It needs a **Geofabrik region** (not a bare
bounds box). The sidecar runs the buildings build (so you also get the web
`.mbtiles` for free), then extrudes the OSM footprints and bundles a zip:

- `3dtiles/tileset.json` + `buildings.glb` — an **OGC 3D Tiles 1.1** tileset
  (ENU→ECEF georeferenced, per-building extruded meshes). This is what a
  **Cesium-capable TAK plugin** (Cesium ion for TAK / GoTAK "3D Tiles") renders
  as true on-device 3D buildings.
- `overlay/<name>.kml` + `.geojson` — the same footprints with heights, as a
  flat/extruded overlay. The KML is listed in the package **MANIFEST**, so
  **stock ATAK imports it with no plugin** (2D footprint / simple extrusion).

Heights come from OSM `height`, else `building:levels` × 3.2 m, else a 6 m
default. Finished packages appear under **3D buildings packages**: **Download**
the zip directly, or **Publish as data package** to register it in
[Data Packages](./data-packages.md) (hashed, RBAC-scoped, Marti-syncable, and
importable over the wire). The extruder is `docker/buildings3d/buildings3d.py`
(pyosmium + mapbox-earcut + pygltflib), bundled into the sidecar image.

> **Why not just reuse the web vector tiles?** Stock ATAK has no vector-tile
> building extrusion — its "3D" is imagery draped over DTED. So the on-device
> path is either a Cesium plugin consuming **3D Tiles**, or a flat **KML**
> overlay. The package carries both so it works with or without a plugin.

## Deliver a package to ATAK

Three ways to get a built **vector package** (the rows under **Streaming
packages**) onto devices:

- **Stream it live (QR enrollment)** — **to ATAK (3D)** builds the import deep
  link `tak://com.atakmap.app/import?url=<descriptor>`, where `<descriptor>` is
  `/api/mapstudio/atak/<name>/descriptor.json` (ATAK **StreamingTiles 4.0.0**).
  It copies the link and renders a **QR**. Scan it on the device — ATAK opens
  Import Manager and streams the package's OpenMapTiles vector tiles, rendering
  **3D building extrusion** from `render_height`. No scanner? **Copy link**, or
  paste the descriptor URL into ATAK's **Import Manager → URL**. A building-only
  package streams as an **overlay** (over the device imagery); a full map streams
  as a base layer.
- **Publish as a data package** — **To data package** bundles the vector
  `.mbtiles` plus its StreamingTiles descriptor into a DE26 zip and registers it
  in [Data Packages](./data-packages.md) (content-addressed, RBAC-scoped,
  Marti-syncable).
- **Add to an existing mission** — **Add to mission** publishes the package (if
  needed), then records an `ADD_CONTENT` change and pushes the mission-change
  CoT, so every EUD subscribed to that mission pulls it over sync — no blob copy.

The same **Add to mission**, **Add to data package** and **Copy link** actions
are also offered inline in the QR panel after you hit **to ATAK (3D)**.

## Tile security (access token)

By default the Map Studio tile and ATAK-descriptor routes are **open** — any
client can fetch them (the operator web map relies on this). To lock them to your
own devices, set a **tile-access token** in the **Tile security** panel:

- **Generate / Regenerate token** mints a fresh secret and turns the lock **on**.
  From then, `/api/mapstudio/tiles/…` and `/api/mapstudio/atak/…` answer only
  requests that present it as `?key=<token>` — or that come from a logged-in web
  session (the console streams via its own bearer). Every **to ATAK (3D)** link
  minted while a token is set embeds it in the descriptor and tile URLs
  (`?key=…`), so a device that scanned the QR streams fine and nobody else can.
- **Regenerating invalidates every old QR link** — re-share them.
- **Disable (open tiles)** clears the token and the routes go public again.

Setting or clearing the token is admin-only and written to the audit log
(`mapstudio.tiletoken.set` / `mapstudio.tiletoken.clear`). The gate is
conditional — it lives in `AuthMiddleware` and runs on every tile/descriptor
request. Unlike the raster basemap proxy (`/api/tiles/`), these routes are
**not** on the public allowlist; they are open only while no token is configured.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/mapstudio/sources` | List the unified tile sources (tile-proxy aliases). |
| GET | `/api/mapstudio/jobs` | List build jobs read live from the queue. |
| POST | `/api/mapstudio/jobs` | Queue a build (`{ name, area \| bounds, minZoom, maxZoom, format }`). `format` is `vector` (default) or `3dbuildings`. 400 if name and area/bounds are missing. |
| DELETE | `/api/mapstudio/jobs/{id}` | Cancel/remove a build and its job files. |
| GET | `/api/mapstudio/packages` | List generated vector packages (name, size, bounds, sample tile). |
| DELETE | `/api/mapstudio/packages/{name}` | Delete a generated package. |
| POST | `/api/mapstudio/packages/{name}/package` | Publish the vector package (`.mbtiles` + StreamingTiles descriptor) as a [Data Package](./data-packages.md). |
| POST | `/api/mapstudio/packages/{name}/mission` | Publish (if needed) + attach the package to a mission (`{ mission }`) — `ADD_CONTENT` + mission-change CoT. |
| GET | `/api/mapstudio/tiles/{name}/{z}/{x}/{y}.pbf` | Serve one vector tile from a package. Conditionally gated (see below). |
| GET | `/api/mapstudio/atak/{name}/descriptor.json` | ATAK StreamingTiles 4.0.0 descriptor the import link points at. Conditionally gated. |
| GET | `/api/mapstudio/packages3d` | List built 3D-buildings packages (name, size, built time). |
| GET | `/api/mapstudio/packages3d/{name}/download` | Download a 3D-buildings package zip. |
| POST | `/api/mapstudio/packages3d/{name}/publish` | Register the zip as a [Data Package](./data-packages.md). |
| GET | `/api/mapstudio/tiletoken` | Current tile-access token + whether the lock is enabled. |
| POST | `/api/mapstudio/tiletoken/regenerate` | Mint a fresh tile-access token (enables the lock). |
| DELETE | `/api/mapstudio/tiletoken` | Clear the tile-access token (tiles open again). |

The management endpoints require the **administrator** role (each returns 403
otherwise). The `tiles` and `atak/…/descriptor.json` routes are
**conditionally gated** (`IsSecuredTileRoute` in the auth middleware): when no
tile-access token is set they are open — the operator map (and any device) fetch
them without a bearer — but once a token is configured they answer only requests
carrying it as `?key=<token>`, or a logged-in web session. Unlike the raster tile
proxy (`/api/tiles/`), they are **not** on the public allowlist (see
[Tile security](#tile-security-access-token)). Queuing a build is audited
(`mapstudio.build`); publishing, mission attach and token changes are audited too
(`mapstudio.package`, `mapstudio.mission.attach`, `mapstudio.tiletoken.*`).

## Related

- [3D Buildings](../3d-buildings.md) — what Map Studio packages render on the operator map.
- [Offline Maps](./offline-maps.md) — raster MBTiles for ATAK basemaps (the **Make ATAK map** target).
- [Map Sources](./map-sources.md) — the tile sources served through the built-in tile server.
- [Operator map tools](../OPERATOR-MAP-TOOLS.md) — the Studio tab on the operator map.
