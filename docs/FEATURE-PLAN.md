# FT-TAK — Feature plan: Alerts, CasEvac, Video, Meshtastic

Design notes for the next capability wave. House rule:
**when in doubt, match the established TAK wire/CoT format.** Storage uses the existing
JSON-repo / EF pattern; no capability needs a hand-written migration (the
schema self-heal adds tables + columns).

Each of these is a *typed CoT* feature at heart — the plumbing (ingest → persist
→ fan-out → SignalR → web; channel + mission routing; the CoT journal) already
exists. The work is: recognise the type, project it for the web, add a web
panel, and (for the bridges) translate to/from an external transport.

---

## 1. CasEvac / MEDEVAC (9-line) — *highest value, do first*
A CasEvac is a CoT event (`b-r-f-h-c`) carrying a 9-line medevac request with a
nested ZMIST report. The field list: ambulatory, litter,
urgent/priority/routine, hlz_marking, freq, friendlies, security,
terrain_*, zmist….

**Build:**
- Parse `detail/_medevac_` + `detail/zMist` attributes off the CoT in the codec,
  persist a `CasEvacReport` (JSON-repo) keyed by uid, journalled like any CoT.
- `GET /api/casevac` (list + detail), `POST /api/casevac` (web raises one →
  emits the `b-r-f-h-c` CoT via `CotFactory` → fans out to ATAK, where it opens
  the native 9-line).
- Web: a "CasEvac" panel + a raise-casevac form (9-line fields), map marker with
  the medevac icon; clicking shows the full 9-line + ZMIST.
- Routes on channels/missions like any CoT (free, already wired).

## 2. Alerts / Emergency (911) — *quick win, pairs with CasEvac*
Emergency beacons are `b-a-*` CoT (`b-a-o-tbl` 911, `b-a-o-can` cancel,
`b-a-g` geofence…). `CotType.IsAlert` already recognises them.

**Build:**
- Persist active alerts (`AlertRecord`: uid, type, callsign, point, time,
  active) — set active on `b-a-o-*`, clear on `b-a-o-can`.
- `GET /api/alerts` (active + history); a loud web banner + map pulse when one
  arrives (SignalR already delivers the frame — just a client treatment + the
  list endpoint).
- Optional: web "cancel alert" → emit `b-a-o-can`.

## 3. Video streams + recordings (MediaMTX) — *medium, infra-dependent*
The server pairs with **MediaMTX** for stream hosting; ATAK video feeds come from Marti
`/Marti/vcm` (video connection manager) returning a `<videoConnections>` XML of
RTSP/RTMP/HLS URLs. Recordings are MediaMTX's saved segments listed back.

**Build (phased):**
- Add MediaMTX to the compose stack (new service) — streams published to it are
  the source of truth.
- `GET/POST /api/videos` (register/list a stream: name, protocol, address,
  path, port) stored in a `VideoStream` repo; serve ATAK's
  `GET /Marti/vcm` as the `<videoConnections>` XML so feeds appear in ATAK.
- `GET /api/videos/recordings` lists MediaMTX recording segments; web player
  (HLS via the browser `<video>`; no new dep if we use hls support/native).
- Web: "Video Streams" (register + play) and "Video Recordings" pages; a map
  camera marker that opens the player.

## 4. Meshtastic bridge — *largest, external transport*
The bridge speaks Meshtastic ↔ TAK over **MQTT** using the Meshtastic protobufs
(`mesh_pb2`, `mqtt_pb2`, `portnums_pb2`): it subscribes to the mesh MQTT topic,
decodes `POSITION_APP`/`NODEINFO_APP`/`TEXT_MESSAGE_APP` packets into CoT
(position → `a-f-G-U-C`, text → GeoChat `b-t-f`), and publishes selected TAK CoT
back onto the mesh. Channel PSK config mirrors a Meshtastic channel.

**Build (phased):**
- A `MeshtasticBridgeService` (hosted service) with an MQTT client
  (MQTTnet — one dependency) subscribing to the configured broker/topic.
- Decode the three core portnums with the Meshtastic protobufs (add the `.proto`
  files to the Infrastructure protobuf set, same as the TAK protos):
  - POSITION_APP → EUD self-position CoT (callsign from NODEINFO),
  - TEXT_MESSAGE_APP → GeoChat,
  - NODEINFO_APP → EUD identity.
  Feed them through the normal `IngestCotCommand` path → they appear on the map
  + fan out to ATAK like any EUD.
- Reverse: subscribe to the broker, re-encode selected TAK CoT (positions/chat)
  as mesh packets and publish (optional, phase 2).
- Config + a "Meshtastic" admin page: broker host/port, topic, channel name +
  PSK, enable toggle, node list (last-heard). Node→EUD mapping stored.

---

## Recommended order & sizing
| # | Feature | Size | Why this order |
|---|---------|------|----------------|
| 1 | **CasEvac (9-line)** | S–M | Pure typed-CoT; high operational value; no new deps |
| 2 | **Alerts/Emergency** | S | Shares the typed-CoT pattern; mostly a web treatment |
| 3 | **Video (MediaMTX)** | M | Needs a compose service + `/Marti/vcm`; player in web |
| 4 | **Meshtastic bridge** | L | New transport (MQTT + protobufs); biggest, do last |

Also still open from the main backlog: GeoChat DMs/rooms (ride on the `<dest>`
routing already built), range-bearing lines, federation (server↔server), OIDC,
RabbitMQ multi-node. Groups/Teams channel routing + the history/timeline + the
data-package builder landed in the current wave.
