# Import

> Admin console → **Import** — `/admin/import`

The universal importer: drop KMZ/KML overlays, CoT files (Cursor on Target —
TAK's XML event format), ATAK map-source XML, TAK data packages (zips), or a
whole folder, and the server classifies everything inside into routable items.
You then choose a destination per item — the live map board, a mission, the
map-source library, the content store — and hit **Apply**. Reach for it when
someone hands you a package of overlays and markers and you want its contents
on the server without unpacking it by hand.

![Import](../screenshots/admin/import.png)

## What you can do

- **Upload files or a whole folder.** Multi-select is supported; folder picks
  keep each file's relative path as its name. Accepted inputs: `.kmz`, `.kml`,
  `.zip`, `.dpk`, `.cot`, `.xml` — or anything, via a zip or folder.
- **Let the server classify the contents.** Zips and TAK data packages are
  walked recursively (nested archives too, up to 4 levels). KML/KMZ geometry
  is converted to CoT objects; `GroundOverlay` imagery in a directly uploaded
  KMZ becomes installable image overlays (a KMZ nested inside an archive
  contributes only its geometry); `customMapSource` XML is detected as map
  sources; CoT `<event>` documents are split into individual events;
  everything else is a plain file.
- **See what the package itself declares.** A `MissionPackageManifest` inside
  a data package is decoded: its per-entry type declarations annotate the rows,
  and plain-file entries the manifest marks `ignore=true` default to skip
  (geometry, CoT, and map-source entries keep their normal defaults).
- **Route each item.** Depending on kind, a row can go to the **live map
  board**, a **mission** (existing, or "New mission…" — created on Apply),
  the **map overlay** list (georeferenced imagery with opacity), the
  **map-source** library, or the **content store** (the same Marti sync blobs
  ATAK file transfer uses, content-addressed by SHA-256). Every row can be
  skipped.
- **Work in bulk.** Dropdowns fan one action out over every row, all rows of
  a type, or the checkbox-selected rows; rows that can't take the action keep
  their current choice. A filter box narrows the table by name, type, or
  manifest annotation.
- **Stay safe around credentials.** Certificate and key material (`.p12`,
  `.pem`, `.key`, …) is skip-only — it is never imported. Package manifests
  are informational and skip-only too; `.pref` files and dotfiles default to
  skip but can be attached as content.

## How a session works

`Inspect` stages the classified payloads server-side under
`{DataDir}/imports/{importId}`; `Apply` re-reads exactly what inspect
classified, executes the plan, then deletes the staging directory. Actions in
the plan are `board`, `mission:<name>`, `overlay`, `mapsource`, `content`, or
`ignore`. Geo overlays and CoT land as map objects; routed to a mission they
also sync to subscribed TAK clients (EUDs — end user devices such as ATAK)
through the normal mission-change broadcast. A `mission:<name>` naming a
mission that doesn't exist yet creates it on the fly. Imported map sources are
deduplicated by name against the existing library.

## API

| Method | Path | Description |
| ------ | ---- | ----------- |
| POST | `/api/import/inspect` | Multipart upload (`file`, repeatable). Classifies the file(s) into items, stages payloads, returns `{ importId, file, items }`. |
| POST | `/api/import/apply` | Body `{ importId, items: [{ id, action }] }`. Executes the routing plan and returns `{ applied: [...] }` with per-item ingest/added counts. Deletes the staged session. |
| GET | `/api/missions/overview` | Mission list; the page uses it to populate the mission-destination dropdowns. |

All endpoints require an authenticated bearer token or API key; any role may
use them (the import routes are not on the admin-only write list).

## Related

- [Missions](./missions.md) — where mission-routed items end up
- [Map sources](./map-sources.md) — the library `mapsource` items install into
- [Data packages](./data-packages.md) — build and publish packages from the server side
- [Plugins](../PLUGINS.md)
