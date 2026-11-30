# Elevation

> Admin console → **Elevation** — `/admin/elevation`

Build DTED elevation data packages from the public Copernicus GLO-30 DEM
(digital elevation model). DTED — Digital Terrain Elevation Data — is the
terrain format ATAK and other EUDs (end-user devices) use for elevation
readouts, viewsheds and route profiles. Reach for this page when devices
operating in an area need offline terrain data: pick a bounding box, the
server builds the package, and devices import it like any other data package.

![Elevation](../screenshots/admin/elevation.png)

## What you can do

- **Queue a build** — give it a name, a DTED level (0 ≈ 1 km posts, 1 ≈ 100 m,
  2 ≈ 30 m) and a WGS84 bounding box (south/west/north/east). The server
  rejects an inverted box or a level outside 0–2.
- **See the cost before you commit** — the form live-counts the covering
  1°×1° tiles and estimates the package size per level, and warns when the
  area exceeds the server's per-job cap (24 tiles; the backend rejects larger
  requests with a 400).
- **Scope the package with groups** — a checkbox picker lists the server's
  teams; selecting none makes the package public to every device, otherwise
  it is visible only to the chosen groups (normal data-package RBAC).
- **Watch progress live** — the jobs table polls every 3 seconds while a job
  is queued or running, showing tiles done/total, the current stage
  (downloading / converting / packaging), skipped ocean tiles, package size
  and a status chip (`queued`, `running`, `done`, `canceled`, `failed` — hover
  a failed chip for the error).
- **Cancel or remove jobs** — Cancel stops a queued/running job; Remove
  deletes the job record after a confirmation. Removing a job does **not**
  delete a package it already published — do that on Data Packages.
- Creates, cancels and deletes are recorded in the server audit log.

## How a build works

For each 1°×1° cell covering the box, the server downloads the matching
GeoTIFF from the public Copernicus GLO-30 bucket, converts it with GDAL
(`gdalwarp` to the level's exact DTED post grid, then `gdal_translate -of
DTED`), and caches the result under `{DataDir}/elevation`. The DTED files are
zipped ATAK-style (`dted/e004/n52.dt2`) into a mission package and registered
as a normal RBAC-scoped data package, so it appears on **Data Packages** and
syncs to devices like any other package — ATAK imports it straight into its
DTED store.

Copernicus has no tiles over open ocean; those cells are skipped and counted
in the progress column. A box that is entirely ocean fails with an error.
Because downloads and conversions are cached, overlapping or repeated areas
re-package quickly, and removing a job keeps the cache warm. Builds run one at
a time — extra jobs wait as `queued` — and anything queued or interrupted by a
server restart re-queues and resumes on boot.

## Web map 3D terrain

Elevation you build here doubles as a **fallback DEM for the web map's 3D
terrain**. The map normally drapes imagery over AWS Terrain Tiles (the global
"terrarium" DEM) for relief. Terrarium is preferred — it's global and smoother —
so online nothing changes. But where terrarium can't be reached (the server is
offline, or a tile is missing) and your built DTED fully covers that tile, the
map synthesises the terrain from the DTED instead. The result: **3D terrain
keeps working in the field, offline, wherever you've built coverage.**

This is automatic and needs no extra step — building elevation for an AO is
enough. It kicks in only on a terrarium miss, so it never overrides the nicer
global data, and finishing a build (or clearing the elevation cache) refreshes
it immediately. Served through the same `/api/tiles/terrarium/{z}/{x}/{y}`
endpoint the web map already uses; no device/ATAK behaviour changes.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/elevation/jobs` | List all elevation jobs plus the server tile cap (`maxTiles`). |
| POST | `/api/elevation/package` | Validate and queue a build; returns `201` with the job. |
| POST | `/api/elevation/jobs/{id}/cancel` | Cancel a queued or running job. |
| DELETE | `/api/elevation/jobs/{id}` | Remove the job record (published package and cached tiles remain). |
| GET | `/api/teams` | List teams — the page uses this to populate the group picker. |

The `/api/elevation` endpoints require an administrator bearer token or API
key; authenticated non-admins get `403`. `GET /api/teams` is available to any
authenticated user.

## Related

- [Data Packages](./data-packages.md) — where finished elevation packages land, and where you delete them.
- [Offline Maps](./offline-maps.md) — the map-imagery counterpart: bbox-scoped MBTiles packages.
- [Access Control](./access-control.md) — manage the teams used to scope a package.
