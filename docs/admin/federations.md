# Federations

> Admin console → **Federations** — `/admin/federations`

Federation is server-to-server linking: two TAK servers exchange CoT (Cursor on
Target, the event format TAK systems share) so units on different servers see
each other. This page manages FT-TAK's table of federation links — the name,
endpoint, protocol version and enabled flag of each remote server.

![Federations](../screenshots/admin/federations.png)

## What you can do

- **List federation links** in a table showing name, endpoint (`host:port`),
  protocol chip (V1/V2), status chip and creation time.
- **Add a link** with name (required), host (required), port (defaults to
  `9000` when blank or not positive), protocol `v1` or `v2` (the form
  pre-selects `v2`) and an enabled checkbox (pre-checked).
- **Edit a link** — all fields are editable; the backend applies a partial
  update, so anything you leave unchanged keeps its value.
- **Enable / disable a link** with one click; the toggle sends only the
  `enabled` flag.
- **Delete a link** after a browser confirmation prompt.

## Status and current scope

New links are stored with status `disconnected`; the field's lifecycle is
`disconnected` → `connecting` → `connected` (or `error`). The status chip shows
that value when present, otherwise it falls back to ENABLED/DISABLED.

These records are the configuration seed of the federation context: per the
domain model, the actual gRPC/TLS connection, group mapping and CoT routing
attach to them in a later phase. Until that lands, the page manages link
definitions and the status stays `disconnected`.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/federations` | List all federation links. |
| POST | `/api/federations` | Create a link. `name` and `host` are required (400 otherwise); `port` defaults to 9000, `protocol` to `v1`, status starts `disconnected`. Returns 201 with the record. |
| PUT | `/api/federations/{id}` | Partial update of `name`, `host`, `port`, `protocol`, `enabled`; omitted fields keep their value. 404 if unknown. |
| DELETE | `/api/federations/{id}` | Delete a link. 204 on success, 404 if unknown. |

All endpoints require an authenticated bearer token or API key (`X-API-Key`
header or an `ftk_…` bearer); writes on this surface are not additionally
restricted to the administrator role.

## Related

- [Dashboard](./dashboard.md) — the federations count appears in the dashboard stats.
- [Network](./network.md) — the server's own listeners and ports.
- [Certificates](./certificates.md) — the TLS certificate authority FT-TAK runs.
