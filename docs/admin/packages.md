# Packages

> Admin console → **Packages** — `/admin/packages`

Packages is FT-TAK's built-in ATAK update server: upload Android APKs (ATAK
plugins or whole apps) here and every enrolled EUD (End User Device — the
phone/tablet running ATAK) can browse, install and update them from ATAK's own
app-management screen, without a Play Store or sideloading.

![Packages](../screenshots/admin/packages.png)

## What you can do

- **List every APK on the update server** — name, Android package name,
  version, plugin type, file size, SHA-256 hash, install flags and publish
  time, newest first.
- **Upload an APK.** The file plus *Name*, *Package name* (e.g.
  `com.atakmap.app.datasync`) and *Version* are required; the server stores the
  APK under `{DataDir}/packages`, computes its SHA-256 and returns the hash.
  Re-uploading the same package name (for the same ATAK version) replaces the
  previous entry.
- **Set advanced metadata** behind the *Advanced options* toggle: platform
  (defaults to `Android`), plugin type (defaults to `plugin`), revision code,
  target ATAK version (e.g. `5.1.0.CIV`), minimum Android OS level, TAK
  prerequisite (e.g. `plugin-api-5.1.0`), a description and an icon image that
  ATAK shows in its app manager.
- **Auto-push an APK to devices** with the *Install on enrollment* and
  *Install on connection* checkboxes — flagged APKs are bundled into the
  device-profile ZIPs ATAK downloads when it enrolls or (re)connects, so the
  app installs without the operator opening the app manager.
- **Delete a package**, which removes both the catalog entry and the APK file
  from disk (after a confirmation prompt).

## How ATAK finds the update server

The enrollment data package and connection profile both set ATAK's
`atakUpdateServerUrl` preference to `https://<server>:<secure port>/api/packages`.
From there ATAK periodically fetches `product.infz` — a ZIP containing a
`product.inf` CSV row per package plus the icon files — and downloads APKs by
file name. These device-facing paths are served even when no packages exist
yet, so a fresh server still syncs clean instead of showing "Last Sync: not
found" in ATAK.

## API

| Method | Path | Description |
|---|---|---|
| GET | `/api/packages` | List all packages with metadata (management view). |
| POST | `/api/packages/upload` | Multipart upload: `apk` file (required), `name`/`packageName`/`version` (required), optional `platform`, `pluginType`, `revisionCode`, `description`, `osRequirement`, `takPrereq`, `atakVersion`, `installOnEnrollment`, `installOnConnection`, `icon`. Returns `{ id, apkHash }`. |
| DELETE | `/api/packages/manage/{id}` | Delete a package record and its APK file. |
| GET/HEAD | `/api/packages/product.infz` | Product catalog ZIP (`product.inf` CSV + icons) for ATAK's app sync. |
| GET/HEAD | `/api/packages/{atakVersion}/product.infz` | Catalog filtered to one ATAK version. |
| GET/HEAD | `/api/packages/repositories.inf` | Newline list of ATAK versions that have packages. |
| GET | `/api/packages/{fileName}` | Download an APK by file name. |
| GET | `/api/packages/{atakVersion}/{fileName}` | Version-prefixed APK download (serves the same flat directory). |

The first three (management) endpoints require a valid bearer token or API
key — any authenticated user; the middleware does not additionally require the
administrator role here. The device-facing paths below them are deliberately
public: ATAK fetches them over the client-certificate TLS port and sends no
web token.

## Related

- [Device profiles](./device-profiles.md) — the enrollment/connection profiles
  that carry *install on enrollment/connection* APKs to devices.
- [EUDs](./euds.md) — the devices that sync against the update server.
- [Data packages](./data-packages.md) — mission data ZIPs, as opposed to app
  APKs.
- [Plugins](./plugins.md) / [../PLUGINS.md](../PLUGINS.md) — server-side FT-TAK
  plugins; this page is for client-side ATAK APKs.
