# Map Sources

> Admin console → **Map Sources** — `/admin/mapsources`

Map Sources manages the server's catalog of ATAK-compatible tile sources —
basemaps and imagery layers described in ATAK's `<customMapSource>` XML format.
Reach for it when you want to hand a tile layer to EUDs (End User Devices —
ATAK/iTAK clients): add the source once here, then let devices import its XML
directly or receive it inside a data package.

![Map Sources](../screenshots/admin/map-sources.png)

## What you can do

- **See every source** with its name, origin (built-in vs custom), zoom range,
  tile type, and tile URL. Two built-ins are seeded on first run — OpenStreetMap
  and ESRI World Imagery — mirroring the web client's default basemaps so the
  web map and ATAK share them.
- **Add a source from a URL template.** Enter a name and a web-style
  `{z}/{x}/{y}` tile URL, plus optional min/max zoom (defaults 0–19) and tile
  type (PNG or JPG). The server stores it in ATAK's `{$z}/{$x}/{$y}` form and
  returns both forms, so the same record serves ATAK and the MapLibre web map.
- **Import ATAK map-source XML.** Upload one or more `.xml` files; each file
  may contain several entries, and the WMS/WMTS/multi-layer variants
  (`customWmsMapSource`, `customWmtsMapSource`, `customMultiLayerMapSource`)
  are accepted too. Sources whose name already exists are skipped, and the
  result message shows the imported/skipped counts.
- **Download a source's XML** with the per-row **Download XML** button — the
  exact `<customMapSource>` document an EUD imports.
- **Export all custom sources** as one ATAK-importable `<customMapSources>`
  collection (the button is disabled while only built-ins exist).
- **Delete custom sources.** Built-in sources cannot be deleted; the backend
  refuses with an error.

## Getting sources onto devices

There are four paths from this page to an EUD:

1. **Download XML** for a single source (or **Export all custom**) and import
   the file in ATAK under its custom map source settings.
2. **Bundle into a data package.** The package builder on the
   [Data Packages](./data-packages.md) page accepts map-source ids and writes
   each source's XML into the package; any device that imports the package
   picks the layers up.
3. **Automatically at enrollment.** Every source in this list rides along in
   the [enrollment profile](./device-profiles.md), so a freshly enrolled ATAK
   imports the same imagery the web map has — no packaging needed.
4. **ATAK "Send to Server".** When a device sends a map-source XML (bare or
   inside a data-package zip) through the Marti sync store, the server scans
   the upload and registers any new sources (deduplicated by tile URL) — they
   appear in this list without any admin action.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/mapsources` | List all sources, built-ins first. |
| POST | `/api/mapsources` | Create a source — `{ name, url, minZoom?, maxZoom?, tileType?, backgroundColor? }`. |
| POST | `/api/mapsources/upload` | Import map-source XML (multipart files, or raw XML body). |
| GET | `/api/mapsources/export` | All custom sources as one `<customMapSources>` XML document. |
| GET | `/api/mapsources/{id}/xml` | One source's `<customMapSource>` XML. |
| DELETE | `/api/mapsources/{id}` | Delete a custom source; built-ins are refused. |

All endpoints require a bearer token or `ftk_` API key. The GET routes are
available to any authenticated user; `POST` and `DELETE` additionally require
the `administrator` role.

## Related

- [Data Packages](./data-packages.md) — bundle map-source XML into packages.
- [Device Profiles](./device-profiles.md) — the enrollment profile that delivers these sources automatically.
- [Offline Maps](./offline-maps.md) — download a source's tiles into MBTiles for offline use.
- [Import](./import.md) — the general file importer can also route uploaded map-source XML here.
