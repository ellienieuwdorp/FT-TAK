# Plugins

> Admin console → **Plugins** — `/admin/plugins`

Plugins manages the server-side plugin system: the built-in default plugins
that ship with FT-TAK (AIS Vessel Feed, ADS-B Aircraft Feed, Claude Assistant,
Watchlist and five more — the full roster is below), and any extra plugins
installed from a `.zip` bundle. Come here to install, enable/disable,
remove or download a plugin; each row links to the plugin's own settings page.

![Plugins](../screenshots/admin/plugins.png)

## What you can do

- **See every installed plugin** — name, version, origin chip (`BUILT-IN` vs
  `UPLOADED`), description and live state: `RUNNING`, `STARTING` (enabled but
  not up yet), `FAILED` (hover the chip for the error) or `DISABLED`.
- **Install a plugin from a `.zip` bundle** (up to 64 MB). A bundle contains
  `plugin.json` — the manifest with `id`, `name`, `version`, `entryAssembly`,
  `entryType` and a `sha256` of the entry assembly — plus the plugin DLLs; the
  full format is in [../PLUGINS.md](../PLUGINS.md). Uploaded code runs with
  full server privileges, so only install bundles you trust.
- **Enable/disable a plugin live.** Toggling starts or stops it in place — no
  server restart. A `FAILED` plugin shows **Retry** instead of **Disable**.
- **Restart an enabled plugin** (`POST /api/plugins/{id}/restart`, audited as
  `plugin.restart`). Stop + start in place: scheduled jobs, CoT ingest filters
  and plugin endpoints are unwound and re-registered against a fresh context —
  useful when a feed wedges without failing. The plugin's settings page has
  the same button. Disabled plugins can't be restarted — enable them instead.
- **Remove a plugin** (after a confirmation prompt). A removed built-in stops
  and moves to the *Removed built-ins* panel, where **Re-add** restores it; a
  removed uploaded plugin has its files deleted from disk.
- **Download an uploaded plugin** as a re-zipped bundle
  (`<id>-<version>.zip`). Built-ins have no downloadable bundle.
- **Open a plugin's settings page** by clicking its name
  (`/admin/plugins/<id>`). The form is rendered from the plugin's declarative
  settings schema — password fields are write-only and come back masked — and
  the page also shows live status. That page has its own API
  (`GET/PUT /api/plugins/{id}/settings`, `GET /api/plugins/{id}/status`), not
  repeated here.

## Built-in vs uploaded

FT-TAK currently ships nine built-ins: AIS Vessel Feed, ADS-B Aircraft Feed,
Claude Assistant, Watchlist, Notification Bridge, Chat Bridge (Telegram),
Intel Summarizer (SITREP), Focus Area and Example Plugin.

Both kinds implement the same `IFtPlugin` contract and are managed
identically; the only differences are provenance and what **Remove** means. A
built-in is compiled into the server, so removing it just hides and stops it —
it can always be re-added from the *Removed built-ins* panel. An uploaded
plugin lives as files under the server's data directory, so removing it is a
real uninstall; keep the original `.zip` (or use **Download** first) if you
might want it back.

## API

| Method | Path | Description |
|---|---|---|
| GET | `/api/plugins` | List all plugins: `id`, `name`, `version`, `author`, `description`, `kind`, `builtIn`, `enabled`, `removed`, `running`, `lastError`, `hasSettings`. |
| POST | `/api/plugins/upload` | Multipart `.zip` bundle upload (≤ 64 MB). Validates the manifest and SHA-256; returns `{ installed, name, version }`. |
| POST | `/api/plugins/{id}/toggle` | Enable/disable (start/stop) a plugin live. Returns `{ id, enabled, removed }`. |
| POST | `/api/plugins/{id}/install` | Re-add a removed built-in plugin. |
| DELETE | `/api/plugins/{id}` | Remove a plugin (built-in: hidden, re-addable; uploaded: files deleted). |
| GET | `/api/plugins/{id}/download` | Download an uploaded plugin as a `.zip` bundle; 404 for built-ins. |

All endpoints require a valid bearer token or API key; everything except the
`GET /api/plugins` listing additionally requires the `administrator` role
(checked in the handler, so admin API keys pass too) — an uploaded bundle is
arbitrary server-side code.

## Related

- [../PLUGINS.md](../PLUGINS.md) — the plugin system overview, `.zip` bundle
  format and trust model.
- [../PLUGIN-DEVELOPMENT.md](../PLUGIN-DEVELOPMENT.md) — writing your own
  `IFtPlugin` against the SDK.
- [Development](./development.md) — the SDK surface plugins can use, including
  REST routes under `/api/plugins/{id}/x/…`.
- [Packages](./packages.md) — client-side ATAK APKs, as opposed to server-side
  FT-TAK plugins.
