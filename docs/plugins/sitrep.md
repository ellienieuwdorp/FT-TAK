# Intel Summarizer (SITREP)

> Plugin · `sitrep` · [Plugins](../PLUGINS.md)

A scheduled Claude digest of the last few hours of net activity — chat, alerts,
and track volumes — written up as a terse shift-change SITREP and posted as a
shared operator note (and optionally to the chat net). Enable it so an incoming
shift can absorb the picture in under a minute instead of scrolling the log.

## What it does

- Registers a scheduled job, **Intel SITREP (Claude)**, on the admin **Schedules**
  page — **disabled by default**, 480-minute (8 h) interval. The page owns the
  cadence; the host calls the plugin back on Run now / when the job is due.
- On each run it reads a lookback window (default 8 h, clamped to ≥1 h) of
  recent CoT from the store, by type prefix:
  - **GeoChat** `b-t-f` (up to 300 events) — `<remarks>` text, oldest first.
  - **Emergency alerts** `b-a-` (up to 100) — time, type, callsign, lat/lon.
  - **CasEvac** `b-r-f-h-c` (up to 50) — time and callsign.
  - **Tracks** `a-` (up to 1000), bucketed by uid prefix into *aircraft (ADS-B)*
    (`ADSB-`), *vessels (AIS)* (`AIS-`), and *ground/own units*, each as a
    distinct-count + report-count line.
- Sends that window to the Anthropic Messages API with a fixed system prompt that
  structures the reply into three uppercase sections — **SIGNIFICANT EVENTS**,
  **ACTIVITY**, **OPEN ITEMS** — plain text, Zulu times, no speculation.
- Posts the result as a **shared note** (author `SITREP`, timestamped) to the
  comms-panel Notes channel, and/or broadcasts it as a GeoChat.
- The GeoChat output is a `b-t-f` message from callsign **SITREP** (uid
  `FT-TAK-SITREP`) to **All Chat Rooms**, fanned out to every group plus
  `__ANON__` — i.e. everyone on the net sees it.
- There is **no demo / keyless mode**: with no API key the run is skipped. The
  settings page shows live status (last run, count posted, last result preview,
  last error).

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| Anthropic API key | `anthropicApiKey` | password | **Required.** Its own `console.anthropic.com` key; no key → the job skips. |
| Model | `model` | text | Anthropic model id. Default `claude-opus-4-8`. |
| Summarize the last (hours) | `lookbackHours` | number | Lookback window. Default `8`, clamped to a minimum of 1. |
| Post as a shared note | `postAsNote` | boolean | Post the SITREP to the comms-panel Notes channel. Default `true`. |
| Also post to All Chat Rooms | `postToChat` | boolean | Also broadcast it as a GeoChat. Default `false`. |
| Extra guidance | `extraGuidance` | textarea | Free text appended to the summarizer's instructions (e.g. "Focus on maritime traffic"). |

The API key is the only field required to function; the model and lookback have
defaults, and both outputs are independent toggles (with both off, a run
generates the SITREP but posts it nowhere).

## How it works

The plugin is not a loop. `StartAsync` registers the schedule and returns; all
work happens in the scheduler's `RunAsync` callback. Each run reads current
settings fresh, bails early with a logged "skipped" if no key is set, builds the
activity window from `ICotStore`, calls Claude (max 2048 tokens), then posts.
An `AnthropicClient` is cached and only rebuilt when the key changes.

Output reaches clients two ways, the note on by default and the chat off: the
**shared note** is written straight to the `Note` admin store and appears in the
comms-panel Notes list for anyone with comms access; the **chat** path builds a
GeoChat and ingests it via `IngestCotCommand` scoped to all current group names
plus `__ANON__`, so it broadcasts to the whole net like any device chat. The job
is **disabled by default** — an operator must enable it (and set a key) on the
Schedules page, where they can also Run now, change the interval, or disable it.
Note that each run makes a billed Anthropic API call, and the chat output is
visible to everyone, so treat the SITREP as unclassified-to-the-net content.

## Related

- [Plugins](../PLUGINS.md) — the plugin system overview and lifecycle.
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — writing your own.
- [Claude Assistant](./claude-assistant.md) — the other Anthropic-backed built-in.
- [Watchlist](./watchlist.md) — generates the alert CoT this plugin summarizes.
