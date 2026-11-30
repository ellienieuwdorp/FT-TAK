# Data Packages

> Admin console → **Data Packages** — `/admin/datapackages`

Manages the server's store of **data packages** — zip archives (ATAK "mission
packages") that EUDs (End User Devices — the phones/tablets running ATAK)
import to receive files, map sources, and other content. Reach for this page to
upload a ready-made package, bundle loose files into a new one, inspect what a
stored package actually contains, or control which teams can see it. Packages
produced elsewhere on the server (Offline Maps and Elevation jobs) land in this
same list.

![Data Packages](../screenshots/admin/data-packages.png)

## What you can do

- **Upload a package file.** The server computes the SHA-256 hash, size, and
  MIME type and stores the blob content-addressed under the data directory —
  uploading identical content twice stores one blob (dedup by hash).
- **Scope a package to teams.** The group picker lists teams from Access
  Control; a package with no groups is public and visible to every device,
  otherwise only the selected teams see it.
- **Build a package.** Give it a name, attach files and/or pick map sources;
  the server assembles an ATAK-importable zip (`MANIFEST/manifest.xml` plus a
  folder of the files), hashes it, stores it, and registers it. Each selected
  map source is bundled as its ATAK `customMapSource` XML, so importing the
  package adds the basemap to the device. `.zip` is appended to the name if
  missing.
- **Explore a package.** Expand a row to list the zip's entries (path, size,
  compressed flag) and download any single entry. Non-zip blobs report
  "not a valid zip" instead of a listing.
- **Download the whole package.** Served with its stored MIME type and name;
  uploads and downloads through this page are recorded in the audit log.
- **Rename or re-scope a stored package** without re-uploading it (Edit).
- **Auto-install a package on enrollment and/or connection** — push it into the
  device profile ATAK fetches, so devices receive it without a manual download
  (see below).
- **Delete a package.** Removes the record; the blob on disk is deleted only
  when no other package record still references the same hash.

## Auto-install on enrollment / connection

A package can ride along in the **device profile** ATAK fetches automatically —
once right after certificate enrollment, and/or on connect — so operators get
your maps, certs or configs without hunting for a download. Open **Edit** on a
package and tick:

- **Install on enrollment** — bundled into the one-shot profile ATAK pulls from
  `/Marti/api/tls/profile/enrollment` right after it enrolls a client
  certificate. Use this for content every new device should start with.
- **Install on connection** — bundled into the profile ATAK pulls on connect
  (`/Marti/api/device/profile/connection`). It installs **once** per change, not
  on every reconnect: flagging (or re-flagging) a package bumps its publish time
  so it re-enters ATAK's `syncSecago` sync window, is delivered again, then
  settles.

Only packages the device's **teams** can see are delivered (the same RBAC group
scope as the rest of the page — a public package reaches everyone). The package
rides inside the profile as a nested mission package, so ATAK imports it
recursively. The generated server-connection package (`*_CONFIG.zip`) is refused
for either flag — auto-installing it would loop enrollment. Flagged packages show
`enroll` / `connect` chips in the Auto-install column.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/datapackages` | List stored packages (id, name, hash, size, MIME type, groups, created). |
| POST | `/api/datapackages/upload` | Multipart upload (`file`, repeated `groups`); hash/size/MIME computed server-side. |
| POST | `/api/datapackages/build` | Build and register a mission-package zip from multipart `name`, repeated `file`, `mapSourceIds` (also accepts existing content `hashes` and `cotUids`). |
| GET | `/api/datapackages/{id}/download` | Download the stored package blob. |
| GET | `/api/datapackages/{id}/contents` | List the entries inside the package zip. |
| GET | `/api/datapackages/{id}/entry?path=…` | Download one entry out of the package zip. |
| PUT | `/api/datapackages/{id}` | Rename, re-scope, or set the auto-install flags (`name`, `groups`, `installOnEnrollment`, `installOnConnection`). |
| DELETE | `/api/datapackages/{id}` | Delete the record; the blob goes too once no record shares its hash. |

All endpoints require an authenticated caller (bearer token or API key); the
write methods (POST/PUT/DELETE under `/api/datapackages`) additionally require
the `administrator` role. The page also reads `GET /api/teams` (group picker)
and `GET /api/mapsources` (builder picker).

## Related

- [Map Sources](./map-sources.md) — the tile-source definitions the builder can bundle.
- [Offline Maps](./offline-maps.md) — MBTiles exports that publish into this package list.
- [Elevation](./elevation.md) — DTED (Digital Terrain Elevation Data) packages, also published here.
- [Access Control](./access-control.md) — the teams that package group scoping refers to.
- [Device Profiles](./device-profiles.md) — the preference entries delivered in the same profile as auto-installed packages.
