# Logs

> Admin console → **Logs** — `/admin/logs`

The Logs page is a live tail of the server's log output, straight from the
browser — no shell access needed. It is the first stop when something
misbehaves: a plugin throwing exceptions, a federation that won't connect, a
client certificate that fails enrollment.

![Logs](../screenshots/admin/logs.png)

## What you can do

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

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | /api/logs | Log tail: `?after=<seq>` returns only newer entries (oldest-first), `limit` capped at 500, optional server-side `level` (minimum, e.g. `Warning`) and `q` (case-insensitive substring over message + category). Returns `{ entries: [{ seq, timestamp, level, category, message, exception }], lastSeq }`. An unknown `level` is a 400. |

The endpoint requires the `administrator` role — a bearer token or an
`ftk_`-prefixed API key resolving to an administrator. Anonymous callers
get 401 from the auth gate; an authenticated non-admin gets 403, since
logs can leak server internals. The page itself passes only
`after` and `limit` and does all filtering client-side; `level` and `q`
are there for scripted use.

## Related

- [Schedules](./schedules.md) — the `purge-server-logs` cleanup job for this buffer
- [Dashboard](./dashboard.md) — live health and process telemetry alongside the logs
- [Plugins](./plugins.md) — plugin log output lands in this same stream
