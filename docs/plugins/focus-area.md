# Focus Area

> Plugin · `focus-area` · [Plugins](../PLUGINS.md)

A server-wide geographic gate: define your area of operations and positioned
track events that fall outside it are dropped at ingest — before they are
stored, fanned out to TAK clients, or drawn on the web map. Enable it to keep
AIS/ADS-B feed traffic (and optionally everything else) scoped to where you
actually care.

## What it does

- Registers a server-wide **CoT ingest filter** (`IPluginCotFilter.ShouldIngest`)
  that runs on every incoming event. Positioned events that match the configured
  type prefixes and sit outside **every** area are dropped before persistence or
  fan-out. Events inside *any* area are kept.
- Also mirrors the parsed areas into the shared **`FocusAreaState`** egress gate,
  consulted by the TAK-client fan-out, the web SignalR broadcaster, and the
  `/api/cot/recent` backfill — so events that pre-date the gate (or slipped past a
  sources-scoped ingest filter) are not delivered either.
- Supports two area shapes, one per line: `bbox: south, west, north, east` and
  `circle: lat, lon, radiusKm` (circle uses a Haversine distance test). An
  optional `# name` labels the area in the web UI. Empty/unparseable list = gate off.
- Filters by **CoT type prefix** (default `a-`, i.e. all tracks). Chat, alerts,
  and control traffic are never filtered unless you add their prefixes.
- **Never drops positionless events** — the `0,0` placeholder and out-of-range
  lat/lon fail open, so chat/presence shapes that ride on placeholder points survive.
- The egress gate carries extra safety exemptions that are *always* delivered
  regardless of position: GeoChat (`b-t-f…`), emergency beacons (`b-a-…`),
  CasEvac 9-lines (`b-r-f-h-c`), control/negotiation (`t-x-…`), and team-member
  presence (unless **Also filter connected EUDs** is on). Direct-messaged
  (`<dest>`-addressed) CoT also bypasses the fan-out gate.
- **Publishes no CoT** and schedules no jobs — it only drops/gates. It tracks
  inspected/dropped counters, the last dropped event, and any parse error, shown
  on the plugin's status.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| Focus areas (one per line) | `areas` | textarea | The `bbox:`/`circle:` lines defining the area(s). Empty = gate off. |
| Apply to CoT types (comma-separated prefixes) | `typePrefixes` | text | Type prefixes the gate applies to. Default `a-` (all tracks). |
| Only filter plugin feeds (AIS, ADS-B, …) | `pluginSourcesOnly` | boolean | Default `true`. Off = also filter every other source (connected devices, web markers, HTTP injects). |
| Also filter connected EUDs (devices) | `applyToEuds` | boolean | Default `false`. On = traffic from connected TAK devices is dropped outside the area, and team-member presence loses its stay-visible exemption. |

No API key or token is required — the plugin is self-contained and has no
external dependency or demo mode. The only field required to do anything is
**`areas`**: with no parseable areas the gate stays off and all events pass.

## How it works

The plugin ships **disabled** — an admin enables it from Admin console →
**Plugins**. On `StartAsync` it parses the `areas` textarea into a snapshot,
pushes that snapshot (plus the EUD mode) into the server-wide `FocusAreaState`,
and registers itself as the ingest filter. `OnSettingsChangedAsync` re-parses
and re-publishes the snapshot live — no restart. Parsed config is swapped
atomically so the hot ingest path never parses text.

Source scoping decides *whose* events the ingest filter inspects:
`plugin:…` feeds (AIS, ADS-B) are always eligible; connected TAK device streams
(`tcp:`/`tls:`) are added when **Also filter connected EUDs** is on; with
**Only filter plugin feeds** off, *every* source is eligible. Eligible events are
then checked against the type prefixes and area geometry.

There is no channel or DM output — the plugin's effect is *subtractive*: it stops
unwanted events from reaching clients. On `StopAsync` (or disable) it lifts the
egress gate immediately via `FocusAreaState.Disable()`, so the fan-out stops
filtering at once; the next `StartAsync` re-reads settings fresh.

Operator notes: **Also filter connected EUDs** is aggressive — your own team
disappears from the map and TAK clients when they leave the area, so leave it off
unless you mean it. Because the gate is subtractive and server-wide, it affects
*all* clients and the web map, not a single user's view.

## Related

- [Plugins](../PLUGINS.md) — the plugin system overview and lifecycle
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — writing your own plugin
- [AIS Vessel Feed](./ais.md) — a `plugin:` feed the gate scopes by default
- [ADS-B](./adsb.md) — another feed the gate scopes by default
