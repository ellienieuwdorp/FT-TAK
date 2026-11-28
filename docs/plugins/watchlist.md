# Watchlist

> Plugin · `watchlist` · [Plugins](../PLUGINS.md)

Watches the live CoT board for specific tracks and broadcasts a GeoChat alert
to the whole net when a watched uid/callsign **appears** or goes **stale** —
dead-man alerting for lone workers and contact-of-interest tracking.

## What it does

- Subscribes to the server's CoT stream (`ICotBroker`) and matches every event's
  `uid` and `callsign` against a list of watch entries you configure — one per
  line, case-insensitive, blank lines and `#` comments ignored.
- Matching is exact, or a **trailing `*` prefix** (e.g. `ADSB-*` watches every
  aircraft, `AIS-*` every vessel, `ANDROID-*` every ATAK EUD).
- Raises a **GeoChat broadcast** (CoT type `b-t-f`, room *All Chat Rooms*, sender
  callsign `Watchlist`, uid `FT-TAK-WATCHLIST`) on three edges:
  - **Appear** — a watched track is seen for the first time: `… appeared on the
    board at <lat, lon>` (only when *Alert on appear* is on).
  - **Stale** — a watched track hasn't reported for *Stale after* minutes: `…
    has NOT reported for N min (last seen <lat, lon>)`.
  - **Recovered** — a track that had gone stale reports again: `… is reporting
    again (<lat, lon>)`.
- Every alert is prefixed: the message text is `<prefix>: <body>` (default
  prefix `WATCHLIST`), so the [Notify](./notify.md) bridge can forward alerts
  that carry the prefix.
- The alert is ingested to **every channel plus `__ANON__`**, so channel-scoped
  and anonymous clients all hear the net alert. Positions read `unknown position`
  when the track has no fix (0/0).
- Ignores its own output (`SourceId` `plugin:watchlist`) so it never alerts on
  its own chat.
- Reports live status on its settings page: watched-entry count, alerts raised,
  last alert text/time, and per-entry last-seen/uid/callsign/stale state.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| Watch entries (one per line) | `entries` | textarea | The uids/callsigns to watch; trailing `*` matches a prefix. **Required** — with no entries the plugin does nothing. |
| Stale after (minutes) | `staleMinutes` | number | Alert when a watched track hasn't reported for this long. Default `30`; `0` disables stale alerts. |
| Alert when a watched track appears | `alertOnAppear` | boolean | Fire an appear alert the first time a watched track is seen. Default `true`. |
| Alert message prefix | `alertPrefix` | text | Prefix on every chat alert (`<prefix>: …`). Default `WATCHLIST`; blank falls back to `WATCHLIST`. |

No API key or external service is needed — the plugin works purely off the
server's own CoT traffic.

## How it works

On enable the plugin spawns two background loops. One reads the CoT broker
stream and, for each event matching a watch entry, records last-seen time, uid,
callsign and position in an **in-memory** map and fires the appear/recovered
alert. The other wakes every 30 seconds, and (when *Stale after* > 0) flags any
watched track whose last report is older than the cutoff, firing one stale alert
per track until it reports again.

Because watch state lives only in memory, a restart (or disable/enable) re-arms
the appear alerts — every current track counts as newly appeared. Editing the
entry list keeps state for unchanged entries (so their edges don't re-fire) and
drops state for entries you removed.

Alerts are sent by building a GeoChat CoT and handing it to the CoT ingest
pipeline, which persists it and fans it out to TAK clients and the web map like
any other chat. **Operators note:** the alert goes to *All Chat Rooms* across
**all channels**, so everyone on the server sees it. Like all FT-TAK plugins,
Watchlist ships **disabled** — an admin enables it from the Plugins console.

## Related

- [Plugins](../PLUGINS.md) — the plugin system and lifecycle
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — write your own
- [Notify](./notify.md) — forwards prefixed chat alerts off-server
- [AIS](./ais.md) · [ADS-B](./adsb.md) — common sources of watched tracks
