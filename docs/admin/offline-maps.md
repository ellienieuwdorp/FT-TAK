# Offline Maps

> Admin console → **Offline Maps** — `/admin/offlinemaps`

Bulk-download a map area (bounding box + zoom range) to the server so the
deployment keeps working without internet. The result is a standard **MBTiles**
file (a single-file SQLite tile archive) that you hand to EUDs — *end-user
devices*, the ATAK/iTAK phones and tablets in the field — or publish as a data
package. Reach for this page before taking a deployment somewhere disconnected.

![Offline Maps](../screenshots/admin/offline-maps.png)

## What you can do

- **Queue an area download** — name, map source, zoom range and a WGS84
  bounding box. The server validates the source and bounds, fetches each tile
  once and writes them into an `.mbtiles` file. Jobs over the **250,000-tile
  cap** are refused up front; shrink the area or lower the max zoom.
- **Estimate first** — get the tile count and approximate size (≈15 KB/tile)
  for the current form before committing, with a warning when it exceeds the
  cap.
- **Watch progress live** — the table polls every 3 seconds while a job is
  queued or running (percent, tiles done/total; failed-tile counts show once
  the job finishes). Running or queued jobs can be **cancelled**.
- **Import an existing `.mbtiles`** — upload one (up to 4 GB) instead of
  downloading; it is verified as readable MBTiles and appears as a finished
  job, selectable as a layer on the operator map.
- **Download the finished `.mbtiles`** — sideload it onto ATAK/iTAK yourself
  (e.g. the `atak/layers` folder or Import Manager).
- **Publish as a data package** — wraps the file into a mission-package zip
  (`imagery/<name>.mbtiles`, contentType "External Native Data" — the same
  shape ATAK itself exports), so devices fetch it over normal package sync.
  A published job shows **Re-publish package** to refresh it.
- **Delete a job** — removes the MBTiles file from the server; data packages
  already published from it stay.

## How a download runs

One job runs at a time. Tiles are fetched politely — 4-way parallelism, an
identifying User-Agent — and the server's web tile cache is consulted first and
primed on the way through, so the admin console and operator web map keep their
basemap offline too. Progress is persisted: a job interrupted by a restart
re-queues automatically, and re-runs cheaply because most tiles are already in
the cache. Mind the tile provider's terms of use: keep areas and zoom levels
modest.

Available map sources (and their max zoom) come from the same source list the
web map uses — see [Map Sources](./map-sources.md).

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/offlinemaps` | List jobs, available tile sources and the tile cap |
| POST | `/api/offlinemaps/estimate` | Tile count and approximate MB for a bbox + zoom range |
| POST | `/api/offlinemaps` | Validate and queue a download job |
| POST | `/api/offlinemaps/upload` | Import an uploaded `.mbtiles` (multipart `file`) |
| POST | `/api/offlinemaps/{id}/cancel` | Cancel a queued or running job |
| POST | `/api/offlinemaps/{id}/package` | Publish a finished job as a data package |
| GET | `/api/offlinemaps/{id}/file` | Download the finished `.mbtiles` |
| DELETE | `/api/offlinemaps/{id}` | Delete a job and its MBTiles file |

All endpoints in the table require the **administrator** role (each handler
checks the authenticated token and returns 403 otherwise; the auth middleware
additionally blocks non-admin writes under `/api/offlinemaps`). Two sibling
routes — `GET /api/offlinemaps/layers` and
`GET /api/offlinemaps/{id}/tiles/{z}/{x}/{y}` — serve finished maps as layers
to the operator map and are available to any authenticated user.

## Related

- [Map Sources](./map-sources.md) — the tile sources offered in the download form
- [Data Packages](./data-packages.md) — where published offline maps land
- [Elevation](./elevation.md) — offline terrain data to pair with offline imagery
