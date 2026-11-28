# ADS-B Aircraft Feed

> Plugin · `adsb` · [Plugins](../PLUGINS.md)

Creates the `_ADS-B_` channel and publishes live aircraft into it as air-track
CoT — from a local readsb/tar1090 receiver, a free public API, or simulated demo
traffic. Enable it to see nearby aircraft on the map and in ATAK alongside your
devices.

## What it does

- **Creates the output channel on start.** On enable it ensures the configured
  channel (default `_ADS-B_`) exists as a `channel` group and refreshes channel
  routing, so clients can subscribe to aircraft without any manual setup.
- **Pulls from one of three sources, first match wins:** demo mode (simulated
  traffic, nothing needed) → a local receiver's `aircraft.json`
  (readsb / tar1090 / dump1090-fa, takes priority when set) → a public
  point-query API (adsb.lol / airplanes.live `/v2/point/{lat}/{lon}/{radius}`,
  radius clamped to 250 nm).
- **Parses both JSON shapes:** receivers expose an `aircraft` array, the public
  APIs an `ac` array. Rows without a hex ICAO or without lat/lon are skipped.
- **Emits one CoT per aircraft.** uid `ADSB-{hex}`, type from the `cotType`
  setting (default `a-n-A-C-F`, neutral civilian fixed-wing), `how="m-g"`,
  position with altitude converted feet→metres HAE. Detail carries the callsign
  (`flight` → registration → hex), an `<fticon>` (map icon + colour), a `<track>`
  with course and ground speed (m/s), and a `<remarks>` line of
  `ICAO · reg · model · alt ft · kn · squawk`.
- **Publishes channel-scoped** via `IngestCotCommand` with source `plugin:adsb`
  into the configured channel; history persistence follows the `persistHistory`
  setting (off = live map only, no CoT-store writes).
- **Throttles per aircraft** (`updateSecondsPerAircraft`, min 1 s) so a fast feed
  doesn't flood the same track, and marks tracks stale after `staleMinutes`.
- **Budgets and backs off the public API.** Requests count against a rolling 24 h
  quota window; the poll interval is auto-floored so `dailyQuota` lasts a full
  day with 10% headroom (500/day → ~192 s, 7,200/day → ~14 s, absolute 5 s
  minimum). A `429` doubles the interval (cap 300 s, honouring `Retry-After`),
  and it eases back toward the floor only after 10 clean polls. All waits get
  ±10% jitter. Local receivers skip this and poll as fast as 2 s.
- **Demo mode** flies three aircraft (airliner / turboprop / GA) orbiting the
  configured centre at realistic speeds, updating every 5 s — a receiver-free way
  to prove the channel and map rendering.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| Local receiver aircraft.json URL | `receiverUrl` | text | readsb/tar1090/dump1090-fa endpoint. Takes priority over the public API when set. |
| Public API base | `apiBase` | text | adsb.lol / airplanes.live `/v2/point` base (default `https://api.adsb.lol`). Used when no receiver URL. |
| adsb.lol API key | `apiKey` | password | Optional, sent as `x-api-key` (public API only). Unkeyed = 500 req/day per IP; free tiers raise it. |
| Daily request quota | `dailyQuota` | number | Your adsb.lol tier's requests/day (default 500). Poll rate is auto-floored to fit it across 24 h. |
| Centre latitude | `lat` | number | Centre of the public-API query circle (default 50.95). |
| Centre longitude | `lon` | number | Centre longitude (default 5.45). |
| Radius (nautical miles) | `radiusNm` | number | Query radius (default 100, public API max 250). |
| Poll every (seconds) | `pollSeconds` | number | Requested cadence (default 10); public API is floored to the quota budget. |
| Channel | `channel` | text | TAK channel the tracks publish into (default `_ADS-B_`, created automatically). |
| CoT type | `cotType` | text | CoT type for aircraft (default `a-n-A-C-F`). |
| Stale after (minutes) | `staleMinutes` | number | Track stale window (default 5). |
| Min seconds between updates per aircraft | `updateSecondsPerAircraft` | number | Per-track throttle (default 5). |
| Map icon | `mapIcon` | select | How aircraft render: `dot` / `aircraft` / `vessel` / `symbol` (default `dot`). |
| Icon colour | `iconColor` | text | Hex colour for the dot/glyph (default `#38bdf8`); blank = affiliation colour. |
| Persist to history | `persistHistory` | boolean | Off (default) = live map only, no CoT-store writes; on = keep track history. |
| Demo mode | `demoMode` | boolean | Simulated aircraft, no receiver needed (default off). |

**No setting is strictly required to run:** with everything at defaults the
plugin hits the keyless public adsb.lol tier around the default centre. Set
`demoMode` for a zero-dependency test, `receiverUrl` for a local feeder, or
`apiKey`/`dailyQuota` to lift the public-API rate limit.

## How it works

The plugin ships **disabled** — an admin enables it from Admin → Plugins. On
enable it creates the channel, then spawns a single background poll loop (it
never blocks start and never orphans a second loop). Each pass picks the source
by priority, fetches, parses, throttles per aircraft, and ingests one CoT per
track into the configured channel — which is fanned out to every subscribed TAK
client and the web map like any device event. The API key is attached per
request as `x-api-key` and is never sent to a local receiver URL.

Editing settings restarts the loop so a new source, channel, or quota takes
effect immediately. `GetStatus()` surfaces live diagnostics on the settings page
(source, connected, positions published, aircraft tracked, keyed, requests this
window, quota reset time, 429 count, effective poll interval). Note the output
channel is visible to anyone subscribed to it, so pick a channel scope that suits
your users.

## Related

- [Plugins](../PLUGINS.md) — plugin system overview and lifecycle
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — build your own
- [AIS Vessel Feed](./ais.md) — the sibling maritime feed, same pattern for ships
- [SITREP](./sitrep.md) — another scheduled built-in feed
