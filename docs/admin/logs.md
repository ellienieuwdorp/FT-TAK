# Logs

> Admin console → **Logs** — `/admin/logs`

The Logs page has two tabs. **Live stream** is a live tail of the server's log
output, straight from the browser — no shell access needed; it is the first
stop when something misbehaves: a plugin throwing exceptions, a federation that
won't connect, a client certificate that fails enrollment. **Audit** is a
searchable trail of who changed what — admin and system actions, with the
source IP and client of each.

![Logs](../screenshots/admin/logs.png)

## What you can do

- **Switch tabs** — *Live stream* (the running process's log tail) and *Audit*
  (the persisted record of admin/system actions). Your choice persists across
  reloads in `localStorage` (`fttak.logs.tab`), defaulting to *Live stream*.
- **Tail the log live** — the page polls `GET /api/logs` every 2 seconds with
  a sequence cursor (`after=lastSeq`), so each poll only transfers entries it
  has not seen yet. On a cold start or after a long pause it drains up to 8
  pages of 500 entries to catch up with the buffer.
- **Read full entries** — each row shows the local time, a level chip (ERROR
  and CRITICAL in red, WARN in amber), the logger category, the message, and
  the full exception text with stack trace when one was attached.
- **Filter by minimum level** — a dropdown from Trace up to Critical (default
  *Info +*). The filter is applied client-side to the rows already buffered,
  so changing it takes effect instantly on everything on screen.
- **Search by text** — a case-insensitive substring filter over the message
  and the category, also applied instantly client-side.
- **Pause / Resume** — pausing stops the polling entirely; resuming catches
  back up via the cursor. **Clear** empties only the browser-side buffer; the
  server's buffer is untouched.
- **Keep your filters** — the minimum level and search text persist across
  page reloads in `localStorage` (`fttak.logs.level`, `fttak.logs.q`);
  Pause and Clear are session-only.
- **Auto-scroll that stays out of the way** — the view sticks to the newest
  entry only while you are already scrolled to the bottom; scroll up to read
  and it stops following.

## How the buffer works

The server keeps a bounded in-memory ring buffer of the most recent **2000**
log events (`InMemoryLogSink`), fed by every logger category in the process —
including plugins — except the sink's own, to avoid feedback loops. Each entry
carries a monotonically increasing sequence number, which is what lets the
page cursor past what it has already shown.

Two things follow from "in-memory":

- A server restart empties the buffer — this page is for live diagnosis, not
  historical audit.
- Nothing is written to disk by this feature; the built-in scheduled job
  **Purge buffered server logs** (see [Schedules](./schedules.md), default
  daily, 7 days) additionally drops buffered lines older than N days, on top
  of the 2000-entry cap.

The browser keeps up to 3000 rows and discards the oldest beyond that.

## Audit tab

The **Audit** tab is a different beast from the live tail: it reads the server's
retained **audit** feed — a record of administrative and system actions written
at the mutating endpoints (login/logout, user, channel, cert, settings, plugin,
mission, gateway, package and map-studio changes). Each entry is recorded as
*who did what to which thing*, and newest entries come first.

- **Search server-side** — the search box queries the backend
  (`GET /api/audit?q=…`), so a search covers the whole retained history, not
  just what the browser has in hand. It is a case-insensitive substring match
  over the actor, action, target, detail, **IP** and **client** fields. The
  search debounces (~350 ms) while you type; an empty box shows the most recent
  page immediately.
- **Read the attribution** — each row shows the timestamp, an actor chip (the
  username, or *system*), the action (e.g. `auth.login`, `channel.assign`,
  `plugin.toggle`), the target, an optional detail, and — when present — the
  source **IP** and the **client** that acted. The IP is XFF-resolved for web
  callers and the socket address for TAK; the client reads `web`,
  `tak-client`, or a device uid/callsign. A `web` client is left off the row to
  cut noise.
- **Refresh / Clear** — **Refresh** re-runs the current query against the
  backend; **Clear** empties the search box (back to the recent page). Unlike
  the live tail there is no polling — the feed is also pushed live over the
  `audit` SignalR channel to admin sessions, and you re-query on demand.

The audit feed is a bounded, JSON-file-backed ring of the **1000** most recent
actions (`AuditLog`, under `data/events/audit.json`), so it survives restarts —
this is the historical trail the live tail deliberately is not. The built-in
scheduled job **Purge audit & event logs** (`purge_audit_log`, see
[Schedules](./schedules.md), default daily, 30 days) trims records older than N
days on top of the 1000-entry cap.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | /api/logs | Log tail: `?after=<seq>` returns only newer entries (oldest-first), `limit` capped at 500, optional server-side `level` (minimum, e.g. `Warning`) and `q` (case-insensitive substring over message + category). Returns `{ entries: [{ seq, timestamp, level, category, message, exception }], lastSeq }`. An unknown `level` is a 400. |
| GET | /api/audit | Audit feed, newest-first: optional `q` (case-insensitive substring over actor, action, target, detail, ip, client — searched across the whole retained ring, not just the page) and `limit` (default 200, the page passes 500; the ring caps at 1000). Returns `[{ id, actor, action, target, detail, at, ip, client }]`. |

`GET /api/logs` requires the `administrator` role — a bearer token or an
`ftk_`-prefixed API key resolving to an administrator. Anonymous callers
get 401 from the auth gate; an authenticated non-admin gets 403, since
logs can leak server internals. The page itself passes only
`after` and `limit` and does all filtering client-side; `level` and `q`
are there for scripted use.

`GET /api/audit` is a read, so it requires an authenticated caller (not the
administrator role); the tab lives in the admin console because that is where
operators look for it. Unlike the live tail, the Audit tab pushes `q` and
`limit` to the server and does the search there.

## Related

- [Schedules](./schedules.md) — the `purge_server_logs` and `purge_audit_log` cleanup jobs for these feeds
- [Dashboard](./dashboard.md) — live health and process telemetry alongside the logs
- [Plugins](./plugins.md) — plugin log output lands in this same stream
