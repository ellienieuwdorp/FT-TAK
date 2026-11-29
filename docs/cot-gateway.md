# FT-TAK CoT Gateway System

A universal framework for bridging external CoT sources into FT-TAK through
**remotely-managed gateways**. The first gateway type is **Meshtastic**; the
design is extensible to other types (APRS, DMR, ADS-B receivers, …) without
touching the core.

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
  "forwardText": true             // relay Meshtastic text as GeoChat
}
```

## HTTP API (`/api/gateways`)

**Admin-gated (console):**
- `GET /api/gateways` — list with computed `health` + `StatusDetail`.
- `POST /api/gateways` — create `{ name, type }`; the server **mints a dedicated
  `ftk_*` API key** for it and returns the gateway + the one-shot install command.
- `PUT /api/gateways/{id}` — update `{ name?, config?, enabled? }` (remote config).
- `DELETE /api/gateways/{id}` — delete the gateway and revoke its key.
- `GET /api/gateways/{id}/install.sh` — the one-shot installer (token-gated), key baked in.

**Gateway-facing (API-key auth, the daemon):**
- `POST /api/gateways/register` — `{ type, version, host }` → upserts liveness.
- `POST /api/gateways/heartbeat` — `{ status, version, detail }` → bumps `LastHeartbeat`.
- `GET /api/gateways/config` — returns this gateway's `Config` for remote management.

CoT itself is posted to the existing `POST /api/cot` with the gateway's API key —
no new ingest path. On any create/heartbeat/status change the server pushes a
`gateway` message over SignalR so the admin page and the operator top-right panel
update live.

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
