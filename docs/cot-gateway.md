# FT-TAK CoT Gateway System

A universal framework for bridging external CoT sources into FT-TAK through
**remotely-managed gateways**. The first gateway type is **Meshtastic**; the
design is extensible to other types (APRS, DMR, ADS-B receivers, …) without
touching the core.

![CoT Gateways admin page](./screenshots/admin/gateways.png)

A gateway is a small daemon that runs next to a radio/sensor (e.g. a Raspberry
Pi with a Meshtastic node on USB), **registers** with the FT-TAK server, pulls
its **configuration from the server UI**, translates its source's data into
**CoT**, and posts it to FT-TAK. The server tracks each gateway's **health** via
a periodic **heartbeat** and shows live status in the admin console and the
operator's top-right panel.

## Goals (from the product owner)

- A CoT gateway system in the **admin** console.
- Gateways **register** themselves; operators **create** them with a **type**.
- First type is **Meshtastic**, working over **USB serial** and **TCP/network**.
- Show gateway **health, status, keep-alive/heartbeat**.
- The gateway daemon is a **separate repo**, in **Go** (runs on Raspberry Pi,
  small static binary), pushed to **git.mattronix.nl + GitHub**.
- **One-shot install**: the daemon is downloaded/`curl`ed straight from the UI,
  with the **gateway API key baked in** — a single command stands it up.
- **Remotely managed**: the gateway's settings (connection mode, device path /
  USB vs TCP host, channel mapping, …) are **controlled from the FT-TAK UI** and
  the daemon polls for them.
- The **website** gets a gateway/Meshtastic feature section.
- The operator **top-right panel** shows gateway status + the gateway list.

## Architecture

```
  ┌──────────────────────┐      HTTPS (API key: ftk_*)       ┌────────────────────┐
  │  ft-cot-gateway (Go)  │  ── POST /api/gateways/register ──▶│    FT-TAK server    │
  │  on a Raspberry Pi    │  ── POST /api/gateways/heartbeat ─▶│                     │
  │                       │  ── GET  /api/gateways/config ───▶ │  gateways table     │
  │  Meshtastic ⇄ CoT     │  ── POST /api/cot (CoT XML) ──────▶│  (EF, additive)     │
  └──────────┬────────────┘                                    │  CotHub (SignalR)   │
             │ USB serial OR TCP (:4403)                       └─────────┬──────────┘
      ┌──────┴───────┐                                                   │ 'gateway' msg
      │ Meshtastic    │                                      ┌───────────┴───────────┐
      │ node (LoRa)   │                                      │  Admin → Gateways      │
      └───────────────┘                                      │  Operator top-right    │
                                                             └────────────────────────┘
```

### Data model — `Gateway`

| Field | Meaning |
|-------|---------|
| `Id` | stable gateway id (also the CoT uid prefix) |
| `Name` | operator-facing label |
| `Type` | `meshtastic` (extensible) |
| `ApiKeyId` | the minted `ftk_*` key this gateway authenticates with |
| `Config` | JSON, **type-specific** settings (see below) — the remotely-managed knobs |
| `Enabled` | operator can pause a gateway |
| `CreatedAt` / `CreatedBy` | provenance |
| `LastHeartbeat` / `LastIp` | liveness |
| `Version` | daemon version reported at register/heartbeat |
| `StatusDetail` | free JSON from the daemon: connection state, mesh node count, last error |

**Health** (mirrors EUD presence): `online` if a heartbeat arrived within ~90 s,
`stale` within 24 h, else `offline`.

### Meshtastic `Config` schema (remotely managed)

```jsonc
{
  "connection": "usb",          // "usb" | "tcp"
  "devicePath": "/dev/ttyUSB0", // when connection == usb (auto-detect if empty)
  "tcpHost": "192.168.1.50",    // when connection == tcp
  "tcpPort": 4403,
  "channel": "_MESH_",           // FT-TAK channel to tag the CoT with (null = __ANON__)
  "callsignPrefix": "MESH-",     // prepended to the node long_name for the CoT callsign
  "cotType": "a-f-G-U-C",        // CoT type for node positions
  "staleSeconds": 300,           // CoT stale window
  "heartbeatSeconds": 30,
  "configPollSeconds": 60,
  "forwardText": true,            // relay Meshtastic text as GeoChat
  "lat": 52.37,                   // gateway location — drives the _gateways_ map marker
  "lon": 4.89                     // (null/blank on either = off the map)
}
```

The operator sets `lat`/`lon` either in the admin **Configure** form or by
**click-to-place** from the map/roster (see *Operator map & roster* below).

## HTTP API (`/api/gateways`)

**Admin-gated (console):**
- `GET /api/gateways` — list with computed `health` + `StatusDetail`.
- `POST /api/gateways` — create `{ name, type }`; the server **mints a dedicated
  `ftk_*` API key** for it and returns the gateway + the one-shot install command.
- `PUT /api/gateways/{id}` — update `{ name?, config?, enabled?, targetVersion? }` (remote config + version pin).
- `DELETE /api/gateways/{id}` — delete the gateway and revoke its key.
- `GET /api/gateways/{id}/install.sh` — the one-shot installer (token-gated), key baked in.
- `POST /api/gateways/{id}/reinstall` — re-reveal the install command + API key for an
  existing gateway (audited), so a host can be re-provisioned without a new gateway.
- `GET /api/gateways/releases` — available releases, the resolved `latest`, and the
  fleet auto-update state, for the admin version picker.
- `PUT /api/gateways/settings` — `{ autoUpdate }` → toggle the fleet-wide "track latest".
- `POST /api/gateways/upgrade` — `{ version?, ids? }` → pin a target version on all
  gateways (or the given ids); the daemons self-update on their next poll.
- `GET /api/gateways/{id}/logs` — tail the gateway's streamed daemon log (for the roster log viewer).

**Gateway-facing (API-key auth, the daemon):**
- `POST /api/gateways/register` — `{ type, version, host }` → upserts liveness.
- `POST /api/gateways/heartbeat` — `{ status, version, detail }` → bumps `LastHeartbeat`.
- `GET /api/gateways/config` — returns `{ config, update }` — this gateway's `Config`
  plus an optional self-update instruction (see *Fleet self-update*).
- `POST /api/gateways/logs` — push daemon log text (plain body), appended to a
  per-gateway rolling log the admin viewer tails.

CoT itself is posted to the existing `POST /api/cot` with the gateway's API key —
no new ingest path. On any create/heartbeat/status change the server pushes a
`gateway` message over SignalR so the admin page and the operator top-right panel
update live.

## Operator map & roster

> Operator map → roster **Gateways** tab + `_gateways_` markers

Beyond the admin console, gateways surface live on the operator's map and roster.

### Map markers

- A gateway with a saved location (`lat`/`lon` in its config) renders as a
  broadcast-**antenna** marker, tinted by live health: **green** when `online`
  (a heartbeat within ~90 s) and **grey** otherwise (degraded / offline /
  never-seen).
- Markers publish on the **`_gateways_`** channel — a real, subscribable channel
  (operators and ATAK clients can select it). The same antenna renders on every
  surface (the web map reads `<fticon value="antenna" color=…>`; ATAK reads the
  `<color argb=…>` detail).
- The marker is published **immediately** on placement or heartbeat (and re-emitted
  every 30 s by the presence service), so a freshly placed or just-heard gateway
  appears within ~1 s. An un-placed gateway (no `lat`/`lon`) has no marker.

### Roster "Gateways" tab

A **Gateways** tab appears in the roster whenever any gateway exists. Each row shows
a health dot (green / amber / red), the type, health, mesh node count (when the
daemon reports it), and last-seen time; the tab badges an alert when any gateway is
not online. Row buttons: **⌖ go to** (recentre on a placed gateway) and **📍 place /
move** (arm click-to-place).

### Click-to-place

Arming placement (the 📍 button, or **Place on map** in the context menu) puts the
map in a **crosshair** cursor with a hint — "Click the map to place *&lt;name&gt;* —
Esc cancels". The next map click writes the clicked lat/lon into the gateway's config
(a `PUT` that merges into the existing config) and drops the marker there. **Esc**
cancels.

### Right-click context menu

Right-clicking a gateway row opens a menu:

- **Go to on map** — recentre on the gateway (shown only when placed).
- **Place on map** — arm click-to-place.
- **Remove from map** — clear the gateway's `lat`/`lon` (the marker disappears).
- **Logs** — open the live log viewer (below).
- **Configure in admin** — jump to `/admin/gateways` (where rename, connection, channel,
  and version pin live).

### Log viewer

The daemon streams its log up to the server (`POST /api/gateways/logs`, authed by the
gateway's own API key; appended to a per-gateway rolling log). **Logs** opens a panel
that tails that log — newest line first, polled every ~3 s. It stays empty until the
daemon pushes; older builds don't stream logs, so update the daemon (fleet
auto-update) first.

## One-shot install

From the Gateways admin page, "Copy install command" yields:

```sh
curl -fsSL "https://<server>/api/gateways/<id>/install.sh?token=<install-token>" | sudo sh
```

The script (served by the server, with the key baked in) will:
1. Detect arch (`aarch64`/`armv7l`/`x86_64`) → pick the matching release asset.
2. Download the `ft-cot-gateway` static binary from the GitHub release.
3. Write `/etc/ft-cot-gateway/config.yaml` with `{ server, apiKey, gatewayId }`.
4. Install + enable + start a `systemd` unit.

Everything else (USB vs TCP, device path, channel, …) is then managed from the UI
— the daemon polls `GET /api/gateways/config` and reconfigures live.

The binary is fetched over **https** from the GitHub release, and installs into a
service-owned dir so the daemon can **self-update** (download + atomic rename) under
the hardened systemd unit's `ProtectSystem=strict`.

## Fleet self-update

> Admin console → **CoT Gateways** → *Software updates* — `/admin/gateways`

Gateway daemons keep themselves current. Each `GET /api/gateways/config` poll can
return an **update instruction**: a resolved release tag, the GitHub download URL for
the daemon's reported architecture (header `X-Gateway-Arch`: `amd64` / `arm64` /
`armv7`), and the asset's **SHA256**. The daemon downloads the binary, verifies the
checksum, and restarts. The server only ever returns an instruction when a verified
checksum exists and the target differs from the running version (header
`X-Gateway-Version`) — otherwise no update.

**Version resolution** (highest priority first):

- **Per-gateway pin** — set under *Configure → Target version*:
  - a concrete tag → that exact release;
  - `latest` → always track the newest release;
  - `hold` → **freeze**: never auto-update, even with the fleet toggle on;
  - blank → follow the fleet auto-update setting.
- **Fleet auto-update** — the *Software updates* toggle: when on, every un-pinned
  gateway tracks the latest release.

**Upgrade all to latest** (and the per-row **Upgrade**) is a one-time bump: it resolves
*latest* to a concrete tag **now** and pins that, so a single click doesn't silently
enrol gateways in perpetual latest-tracking (that's the toggle, or a per-gateway
`latest` pin). The version picker is fed by `GET /api/gateways/releases`. Pins and the
running/target version show in the gateways table (a `→ tag` or `frozen` chip).

## The Go daemon (`ft-cot-gateway`)

- Connects to a Meshtastic node over **USB serial** (115200, the `0x94 0xc3`
  length-framed protobuf stream) **or TCP** (`:4403`, same framing).
- Handshake (`want_config_id`), then streams `FromRadio`; decodes `NodeInfo`,
  `Position` (`POSITION_APP`), and text (`TEXT_MESSAGE_APP`).
- Translates: a node **Position** → a friendly-unit CoT (`a-f-G-U-C`, uid
  `meshtastic-<nodeId>`, callsign `<prefix><long_name>`); a **text message** →
  GeoChat CoT. POSTs to `/api/cot`.
- **Registers** on start, **heartbeats** every `heartbeatSeconds`, **polls config**
  every `configPollSeconds` and reconnects when the connection settings change.
- Ships as a static binary for `arm64`/`armv7`/`amd64`, a `systemd` unit, and a
  `Makefile`/GitHub Actions release. MIT licensed, matching FT-TAK.

## Extending to new gateway types

A new type adds: a `type` string + a `Config` schema (UI form) + a daemon (its
own repo or a plugin of `ft-cot-gateway`). The server's registry, heartbeat,
health, install, and CoT-ingest paths are **type-agnostic** and reused as-is.

## Related

- [Meshtastic](admin/meshtastic.md) — the built-in Meshtastic bridge
- [API Keys](admin/api-keys.md) — the `ftk_*` keys gateways authenticate with
- [Operator map tools](OPERATOR-MAP-TOOLS.md) — the roster + map surfaces gateways plug into
- [Network](admin/network.md) — server ports and the public base URL baked into installers
