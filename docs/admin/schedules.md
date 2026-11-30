# Schedules

> Admin console → **Schedules** — `/admin/schedules`

The Schedules page plans the server's recurring maintenance jobs — purging old
CoT events (Cursor on Target, the TAK position/event messages), expired login
tokens, stale EUDs (End User Devices — the phones and radios on the roster),
old log records, orphaned temp/staging files left by crashed builds, and the
Let's Encrypt certificate renewal check. Reach for it when the database is
growing, or when you want to force a sweep right now instead of waiting for its
interval.

![Schedules](../screenshots/admin/schedules.png)

## What you can do

- **See every job at a glance** — name and description, an ENABLED/DISABLED
  chip, the interval (shown as `30m` / `6h` / `1d`), the age threshold
  ("Older than Nd"), the last run with its one-line result, and the computed
  next run. The table refreshes itself every 30 seconds.
- **Enable or disable a job** — a disabled job is skipped by the scheduler
  entirely.
- **Reschedule a job** — **Edit** opens a form with two fields: the interval
  in minutes and the "older than" age threshold in days. Only positive values
  are applied; leaving a field empty keeps the current value.
- **Run a job immediately** — **Run now** executes the job on the spot and
  shows its result inline, e.g. `Purge old CoT events: deleted 1240 CoT
  event(s) older than 30d (latest per uid kept) (180 ms)`. The button is
  disabled while a run is in flight, or when the job is not *runnable* —
  meaning no runner is registered for its kind, which happens when the plugin
  that owns the job is stopped or removed.

You cannot create or delete jobs from this page: the job kinds are defined in
code and the rows are seeded by the server at boot (plugins seed theirs when
they register). The data-retention sweep configured under Settings runs
independently of this page.

## How jobs run

A background scheduler wakes once a minute and runs every enabled job whose
interval has elapsed since its last run (a job that has never run is due
immediately). Jobs run sequentially — these are maintenance sweeps, not
latency-sensitive work — and the first pass waits one minute after boot. A
runner that throws records `failed: <message>` as the last result instead of
crashing the scheduler. Each job's "older than" parameter defines what *old*
means for its kind:

| Job (seeded) | Kind | Default | What it does |
| --- | --- | --- | --- |
| Purge expired auth tokens | `purge_expired_tokens` | on, daily, 1d | Deletes web login tokens that expired more than N days ago |
| Purge old CoT events | `purge_cot` | off, daily, 30d | Deletes CoT events older than N days, keeping the latest per uid |
| Purge stale EUDs | `purge_stale_euds` | off, daily, 30d | Removes roster entries unseen for N days (they return on reconnect) |
| Purge audit & event logs | `purge_audit_log` | on, daily, 30d | Deletes audit-trail and server-event records older than N days |
| Purge buffered server logs | `purge_server_logs` | on, daily, 7d | Drops admin-Logs ring-buffer lines older than N days |
| Purge orphaned temp files | `purge_temp_files` | on, 6h, ≥2h | Deletes write-then-rename staging files left by a crashed build — `.tmp-*` package zips under `datapackages/`, `*.tmp*` cache tiles under `tiles/`, and `.warp-*`/`*.tmp*` GDAL scratch under `elevation/` |
| Renew Let's Encrypt certificate | `acme_renew` | on, daily, 30d | Re-orders the ACME public certificate within N days of expiry (no-op unless public-cert mode is acme) |

The temp-file sweep is the exception to the "older than" column: it floors
*old* at 2 hours no matter the threshold (the seeded 0 days keeps that floor),
so a package, tile, or elevation build still in flight is never deleted — it
also runs ~1 minute after each boot to clear the previous crash's junk. Raise
the "older than" days only if you want an even more cautious sweep. The Map
Studio sidecar cleans its own `work/` directories, so those are left to it.

Plugins can add their own jobs (kind `plugin:{pluginId}:{jobId}`). The row is
seeded on the plugin's first registration; after that your schedule, enabled,
and parameter edits win — only the name and description resync.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | /api/jobs | List all jobs, ordered by name: `[{ id, name, kind, description, enabled, intervalMinutes, paramDays, lastRunAt, lastResult, lastDurationMs, runnable, nextRunAt }]`. `nextRunAt` is `lastRunAt + interval` when enabled, else null. |
| PUT | /api/jobs/{id} | Partial update `{ enabled?, intervalMinutes?, paramDays? }`; interval and days apply only when > 0. 404 for an unknown id; returns the updated job. |
| POST | /api/jobs/{id}/run | Run the job now and record the outcome. Returns `{ id, result, durationMs }`; 404 for an unknown id, 400 `{ error }` when no runner exists for the job's kind. |

All endpoints require a valid bearer token or `ftk_` API key; the write routes
(PUT and POST) additionally require the `administrator` role and answer 403
otherwise, while GET is open to any authenticated user.

## Related

- [Logs](./logs.md) — the ring buffer that `purge-server-logs` trims
- [Certificates](./certificates.md) — the ACME setup the renewal job services
- [Settings](./settings.md) — the independent data-retention sweep
- [Plugins](./plugins.md) and [PLUGINS.md](../PLUGINS.md) — how plugins register their own scheduled jobs
