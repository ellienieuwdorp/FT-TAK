# Development

> Admin console → **Development** — `/admin/development`

A plugin SDK reference card with live server introspection. Reach for it when
you are writing an FT-TAK plugin — it shows the current SDK version, a
catalogue of everything a plugin can do (with the exact SDK member or host
service behind each capability), copy-paste code snippets for the common
tasks, and live tables of the HTTP endpoints and scheduled jobs that running
plugins have actually registered on this server.

![Development](../screenshots/admin/development.png)

## What you can do

- **Check the SDK version** — shown in the page header (`SDK 1.1.0` today);
  the server bumps it whenever the plugin SDK's public surface changes.
- **Browse the capability catalogue** — nine cards served by the backend, each
  naming a capability and the member that powers it: register HTTP endpoints
  (`context.MapEndpoint`), scheduled jobs (`context.RegisterScheduledJobAsync`),
  update the map with CoT (Cursor-on-Target, the TAK event format) via
  `CotFactory` + the ingest command handler, send and receive comms through
  `ICotBroker`, manage users/groups/channels through `IAdminStore<T>`, work
  with missions, read the EUD (end-user device) roster and resolve device
  owners, read schema-driven plugin settings and server config, and persist
  state in a per-plugin data directory or the shared database.
- **Copy working snippets** — a minimal `IFtPlugin` skeleton, an endpoint
  registration, a scheduled job, CoT map injection, a GeoChat (TAK chat
  message) send/receive loop, user/group CRUD, and a `plugin.json` manifest
  for packaging an uploadable `.zip` bundle.
- **See registered plugin endpoints live** — every route a running plugin has
  mapped under `/api/plugins/{id}/x/…`, with its method, owning plugin, a
  description, and an auth chip: `token` (any authenticated user) or `admin`
  (the endpoint set `RequireAdmin`). Enable the built-in Example Plugin to see
  three sample rows.
- **See registered plugin jobs live** — scheduled jobs seeded by plugins
  (their `kind` starts with `plugin:`), with enabled state, interval in
  minutes and the last run's result. The jobs themselves are managed on
  [Schedules](./schedules.md).
- **Follow the packaging rules** — compile a class library against
  `FrostTak.Plugins`, zip the DLL with a `plugin.json` whose `sha256` matches
  the entry assembly, don't bundle `FrostTak.*` / `Microsoft.*` / `System.*`
  (they resolve from the host), and upload it on **Plugins** (64 MB cap).

The page is read-only: it introspects, it never mutates. The full narrative
guide this page summarises is
[PLUGIN-DEVELOPMENT.md](../PLUGIN-DEVELOPMENT.md); the runnable reference is
the built-in Example Plugin (`ExamplePlugin.cs`).

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/dev/info` | Returns `sdkVersion`, the `capabilities` catalogue, `pluginEndpoints` (method, path, plugin, `requireAdmin`, description) and `pluginJobs` (plugin-seeded scheduled jobs). |

The endpoint requires an administrator bearer token or API key — it reveals
the server's plugin surface, so non-admin callers are refused.

## Related

- [Plugins](./plugins.md) — upload, enable/disable, remove and configure plugins; where a packaged `.zip` is installed.
- [Schedules](./schedules.md) — the admin page where plugin-registered jobs run, with intervals and "Run now".
- [API Keys](./api-keys.md) — mint the tokens that call plugin endpoints.
- [PLUGIN-DEVELOPMENT.md](../PLUGIN-DEVELOPMENT.md) and [PLUGINS.md](../PLUGINS.md) — the full developer guide and the bundle/trust model.
