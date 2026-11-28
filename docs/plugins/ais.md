# AIS Vessel Feed

> Plugin · `ais` · [Plugins](../PLUGINS.md)

Streams live ship positions from [aisstream.io](https://aisstream.io) into a dedicated TAK channel as surface-track CoT, so vessels appear on the map and in ATAK for anyone subscribed to that channel. Enable it when you want maritime traffic alongside your other tracks; a keyless demo mode lets you verify the plumbing first.

## What it does

- On start, ensures a **channel group** named `_AIS_` (configurable) exists — creating it as a `channel`-type group and refreshing channel routing if missing.
- Opens a WebSocket to `wss://stream.aisstream.io/v0/stream`, sends a subscription (`APIKey`, `BoundingBoxes`, `FilterMessageTypes: ["PositionReport"]`) within aisstream's 3-second window, and reads `PositionReport` messages.
- Publishes each vessel as one CoT event, UID `AIS-{MMSI}`, default type `a-n-S-X-M` (neutral surface merchant), `how="m-g"`, scoped to the `_AIS_` channel so only EUDs subscribed to it receive the traffic.
- Fills the CoT `<detail>` with `<contact callsign>` (ship name, or `MMSI {n}` if unknown), an `<fticon>` for web-map rendering (icon + colour), a `<track>` (course in degrees, speed converted knots→m/s), and `<remarks>` like `AIS MMSI 123456 SOG 12.3 kn COG 45°`.
- Throttles to at most one update per vessel per `updateSecondsPerVessel` (AIS class A transmits every 2–10 s); stale (`102.3` SOG / `360` COG) sentinel values are dropped to n/a.
- Caches the last 3 points per vessel and **re-emits** every vessel heard within the stale window every 20 s (live-only, never persisted) so a freshly loaded web client repopulates the whole fleet in one cycle instead of waiting for each vessel's next sporadic push.
- Reconnects with exponential backoff + ±10% jitter: ordinary network drops cap at 60 s; subscription rejections (`{"error":...}`, e.g. a bad key) cap at 300 s.
- **Demo mode** fabricates three vessels (FROST TRADER, SOLENT STAR, CHANNEL PILOT) orbiting slowly off the Solent, updating every 10 s — no API key required.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| aisstream.io API key | `apiKey` | password | **Required** for live data. Free key from aisstream.io; leave empty to run demo mode only. |
| Bounding boxes | `boundingBoxes` | textarea | JSON list of `[[lat1,lon1],[lat2,lon2]]` boxes to subscribe to. Default is worldwide (high traffic); invalid JSON falls back to worldwide. |
| Channel | `channel` | text | TAK channel the tracks are published into, created automatically. Default `_AIS_`. |
| CoT type | `cotType` | text | CoT type for vessels. Default `a-n-S-X-M` (neutral surface merchant). |
| Stale after (minutes) | `staleMinutes` | number | CoT stale window and the cutoff for dropping un-heard vessels. Default `10`. |
| Min seconds between updates per vessel | `updateSecondsPerVessel` | number | Per-MMSI throttle. Default `15`. |
| Map icon | `mapIcon` | select | Web-map glyph: `dot`, `vessel`, `aircraft`, or `symbol` (MIL-STD-2525). Default `dot`. |
| Icon colour | `iconColor` | text | Hex colour for the dot/glyph, e.g. `#7CFC00`. Blank uses the default affiliation colour. |
| Persist to history | `persistHistory` | boolean | Off (default) = live only, not written to the CoT store. On = keep track history. |
| Demo mode (simulated vessels, no key needed) | `demoMode` | boolean | Simulate three vessels for testing. Default off. |

The **API key** is the only setting required for real data — with no key and demo mode off, the plugin idles and reports `No aisstream.io API key configured (enable demo mode to test without one)`. Demo mode is the keyless fallback.

## How it works

The plugin ships **disabled**; an admin enables it from the Plugins console. `StartAsync` ensures the channel, then spawns two background loops it owns for its lifetime: a **stream loop** and a **re-emit loop**. The stream loop picks demo mode, idle (no key), or the live aisstream connection on each pass and reconnects on failure with the backoff described above. Incoming position reports are deduped per vessel, cached, and ingested through `ICommandHandler<IngestCotCommand>` with the channel scope set — the same ingest path a device event takes, so vessels fan out to subscribed TAK clients and the web map. The re-emit loop re-publishes cached positions every 20 s (always `Persist: false`) and prunes vessels past the stale window so they fall off the map.

Output is **channel traffic only** — there are no DMs, GeoChat posts, or notes. Anyone subscribed to the `_AIS_` channel sees every vessel, so scope membership accordingly. Changing any setting restarts both loops (`OnSettingsChangedAsync` → stop/start), since the subscription itself depends on the key and bounding boxes. `GetStatus` surfaces connection state, messages received, tracked/cached vessel counts, last message time, last error, and reconnect/backoff figures on the settings page.

## Related

- [Plugins](../PLUGINS.md) — the plugin system overview and lifecycle
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — building your own
- [ADS-B Aircraft Feed](./adsb.md) — the sibling air-track feed, same ingest pattern
- [Watchlist](./watchlist.md) — alert on tracks of interest, including vessels
