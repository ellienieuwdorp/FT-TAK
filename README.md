# FT-TAK

**Frost Technologies Team Awareness Kit server** — a C#/.NET 9 TAK server
built on Domain-Driven Design and CQRS, with a full browser TAK client
front end. Themed and architected like FT-ESS.

Wire-compatible target clients: ATAK, iTAK, WinTAK, TAKAware, TAKX, CloudTAK, PyTAK.

See [`DESIGN.md`](./DESIGN.md) for the architecture and bounded-context map,
[`FEATURES.md`](./FEATURES.md) for the full living feature list, and the
[admin console guide](./docs/admin/README.md) for a screenshotted doc of every
admin menu item.

## Screenshots

**Operator map** — live air tracks, a no-fly-zone geofence, markers, roster and GeoChat:

![Tac map](docs/screenshots/tac-map-air.png)

| Geofences & draw tools | Admin dashboard | Plugins | Network |
|---|---|---|---|
| ![Operator map](docs/screenshots/operator-map.png) | ![Dashboard](docs/screenshots/admin-dashboard.png) | ![Plugins](docs/screenshots/admin-plugins.png) | ![Network](docs/screenshots/admin-network.png) |

## Features

**TAK server core**

- Full TAK streaming wire protocol in one shared connection core: XML CoT framing,
  `t-x-c-t` keep-alive, TAK Protocol v1 protobuf negotiation + `0xbf`-framed
  `TakMessage` codec — plaintext (`:8087`) and mTLS (`:8089`) listeners
- Certificate enrollment for ATAK/iTAK/WinTAK (`signClient/v2`, Basic or QR
  one-time-token auth), own CA, client-cert revocation + CA-signed CRL,
  EUD device profiles, enrollment/connection data packages, ATAK update server
- Marti API surface: Missions / Data Sync (create, subscriptions, changes journal,
  hash-addressed content sync), contacts, video (`/Marti/vcm`), device profiles
- Channels (TAK in/out groups): per-user and per-group assignment, device channel
  selection honored (deselect-all = silence), `<dest>`-addressed DM routing;
  My Devices self-tuning of every EUD you own + admin Dispatch of any device's
  per-channel in/out
- Geofencing (circle/polygon, enter/exit COT events, alert CoT to chosen groups),
  live CoT event + audit feeds, data retention sweeps, scheduled jobs
- CQRS Clean Architecture (`Domain → Application → Infrastructure → Api`),
  EF Core on SQLite (zero-dep) or Postgres, realtime SignalR push (`/hub/cot`)

**Browser TAK client**

- MapLibre operator map: live affiliation-coloured tracks, GPU track layer that
  stays smooth under thousand-track ADS-B/AIS feeds, satellite/street/topo/dark
  basemaps, 2D/3D/3D+ view modes (terrain-draped imagery, extruded 3D buildings,
  instanced three.js air & sea models), timeline playback
- Maps & tools: ATAK map-source import (WMS/WMTS + XML variants), server-side
  tile-cache proxy for basemaps/overlays, offline MBTiles area downloads,
  Map Studio (draw a bbox or pick a region → background Planetiler build →
  offline MBTiles + 3D-buildings vector packages, all ATAK-packageable),
  DE26-style data-package export of maps
- Importing: drag-and-drop data packages and folders (recursive package walk,
  manifest decode, per-file actions, bulk import into missions)
- Draw tools (geofences, shapes, CasEvac 9-line), roster with fly-to, GeoChat +
  shared notes, missions with right-click management, timeline playback,
  mobile shell (chat + admin, no WebGL)
- Admin console ([guide — every menu item documented with screenshots](./docs/admin/README.md)):
  dashboard, users/certificates, access control (RBAC),
  configurable service ports + per-listener certificate source (self-signed /
  Let's Encrypt / custom), port firewall with IP allowlists, schedules, live
  log tail, API keys, Swagger at `/api/docs`

**Plugins**

- In-process plugin system: SDK contract, `.zip` upload with sha256 + zip-slip
  guards, per-plugin settings schema, scheduled jobs, CoT ingest filters
- Built-ins: ADS-B aircraft feed, AIS vessel feed, Telegram chat bridge,
  watchlist alerts, notification bridge (ntfy / Telegram / webhook), focus-area
  ingest gate, Claude assistant (DM `@claude` from ATAK), scheduled SITREP digest

**Integrations**

- [OpenTAK Onboarding Portal](https://github.com/mattronix/opentak-onboarding-portal)
  works out of the box: FT-TAK serves the portal-facing API contract
  (login/session semantics, user add/delete/activate, certificates, EUDs,
  groups, Meshtastic QR) so self-service registration, approval emails and
  QR one-time-token device enrollment all run against FT-TAK
- CoT Gateways: remote edge daemons (e.g. a Meshtastic bridge) enroll with a
  dedicated `ftk_` API key, report health over heartbeats, and poll
  remotely-managed config — admin + roster UI
- MediaMTX for video streams, Meshtastic bridge over MQTT, ATAK update server
  for APK distribution

## Quickstart

```bash
# from the repo root
dotnet test                                   # 13 green
dotnet run --project src/FrostTak.Api         # API on :5080 (dev), CoT on :8087

# in another shell — inject a CoT event and read it back
curl -s localhost:5080/api/health
curl -s -X POST localhost:5080/api/cot --data-binary \
  '<event version="2.0" uid="DEMO-1" type="a-f-G-U-C" how="m-g"
     time="2026-01-01T00:00:00Z" start="2026-01-01T00:00:00Z" stale="2026-01-01T00:05:00Z">
     <point lat="51.5" lon="-0.12" hae="42" ce="3" le="9999999"/>
     <detail><contact callsign="DEMO01"/><__group name="Cyan" role="Team Member"/></detail>
   </event>'
curl -s localhost:5080/api/cot/recent
```

Point a real TAK client at `tcp://<host>:8087` (plaintext) to stream live.

## Docker (local dev / test env)

```bash
docker compose up --build -d          # API + Postgres
curl localhost:5080/api/health        # {"status":"ok",...,"provider":"postgres"}
docker compose logs -f api            # follow server logs
docker compose down                   # stop (add -v to wipe the db volume)
```

- `http://localhost:5080` — REST + SignalR (`/hub/cot`)
- `tcp://localhost:8087` — plaintext CoT stream for TAK clients

The compose stack runs against Postgres (the realistic server path); the schema
is created at first boot. For a zero-dependency run use SQLite via
`dotnet run --project src/FrostTak.Api`.

## Layout

```
src/FrostTak.Domain          pure domain (Cot, Presence, …)
src/FrostTak.Application     CQRS handlers, ports, options
src/FrostTak.Infrastructure  EF Core persistence, in-proc broker, clock
src/FrostTak.Api             minimal-API host, TCP listener, SignalR hub
tests/FrostTak.Domain.Tests  xUnit
```

## Configuration

`FtTak` section of `appsettings.json`, overlaid by `{DataDir}/settings.json`:

```json
{ "FtTak": { "DataDir": "data",
    "Database": { "Provider": "sqlite", "ConnectionString": "" },
    "Tcp": { "Enabled": true, "Port": 8087 },
    "PresenceWindowSeconds": 300 } }
```

Set `Database.Provider` to `postgres` with a `ConnectionString` for the server stack.
