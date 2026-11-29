# Map Studio

> Admin console → **Map Studio** — `/admin/mapstudio`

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
- **Manage packages** — finished builds appear under **Packages** (name, size,
  built time). Open the **tiles** link to fetch a real sample tile, or delete a
  package you no longer need.
- **Make an ATAK map** — in **Bounds box** mode, **Make ATAK map** hands the
  area to [Offline Maps](./offline-maps.md), which builds a **raster** `.mbtiles`
  that ATAK actually imports. Map Studio's own output is **vector** (web-only);
  ATAK basemaps are raster, so this is the path to a packageable ATAK basemap.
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

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/mapstudio/sources` | List the unified tile sources (tile-proxy aliases). |
| GET | `/api/mapstudio/jobs` | List build jobs read live from the queue. |
| POST | `/api/mapstudio/jobs` | Queue a build (`{ name, area \| bounds, minZoom, maxZoom }`). 400 if name and area/bounds are missing. |
| DELETE | `/api/mapstudio/jobs/{id}` | Cancel/remove a build and its job files. |
| GET | `/api/mapstudio/packages` | List generated vector packages (name, size, bounds, sample tile). |
| DELETE | `/api/mapstudio/packages/{name}` | Delete a generated package. |
| GET | `/api/mapstudio/tiles/{name}/{z}/{x}/{y}.pbf` | Serve one vector tile from a package. |

The management endpoints require the **administrator** role (each returns 403
otherwise). The `tiles` route is **public map data** — allowlisted in the auth
middleware like the raster tile proxy so the map (and ATAK via the proxy) can
fetch without a bearer. Queuing a build is recorded in the audit log
(`mapstudio.build`).

## Related

- [3D Buildings](../3d-buildings.md) — what Map Studio packages render on the operator map.
- [Offline Maps](./offline-maps.md) — raster MBTiles for ATAK basemaps (the **Make ATAK map** target).
- [Map Sources](./map-sources.md) — the tile sources served through the built-in tile server.
- [Operator map tools](../OPERATOR-MAP-TOOLS.md) — the Studio tab on the operator map.
