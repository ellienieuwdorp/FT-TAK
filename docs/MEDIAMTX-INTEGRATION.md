# MediaMTX video integration — FT-TAK auth + publish (OpenTAKServer-style)

Status: **groundwork committed, backend + web wiring + live verify pending.**
Gives FT-TAK a real video gateway: RTSP/RTMP in, WebRTC/HLS out, every action
authorized by FT-TAK accounts, published streams auto-appearing as map feeds,
and recording into the folder the Recordings tab already reads.

Done so far (committed, additive — does not touch the running api/web/db):
- `docker/mediamtx.yml` — gateway config: `authMethod: http` → FT-TAK, WebRTC +
  low-latency HLS enabled, recording to `/recordings`, `runOnReady/NotReady`
  publish hooks.
- `docker-compose.prod.yml` — `mediamtx` service (RTSP 8554, RTMP 1935,
  HLS 8888, WebRTC 8889 + ICE 8189), sharing `./.data/videos/recordings`.

## Remaining work (one focused build + end-to-end verify)

### 1. FT-TAK auth hook — `POST /api/mediamtx/auth`
MediaMTX POSTs JSON `{ user, password, ip, action, path, protocol, id, query }`
for every publish/read. Validate and return **200 allow / 401 deny**:
- `action=publish`: require a valid FT-TAK login (reuse `PasswordHasher.Verify`
  against the `User` store) OR a per-feed **stream key** (new `VideoStream.StreamKey`,
  random, passed as the RTSP password). The authenticated user must be allowed
  to publish that `path`.
- `action=read`: require a valid session/login; scope by channel if the feed is
  channel-tagged (reuse `WebChannelScope`/`ChannelRouting` so video honours the
  same visibility as CoT). Allow the web player by forwarding its bearer.
- Allowlist internal hook calls via the `X-MediaMTX-Hook: <secret>` header
  (`MediaMtx:HookSecret`, env `MEDIAMTX_HOOK_SECRET`) and add `/api/mediamtx/*`
  to `AuthMiddleware` public prefixes (the hook does its own secret check).

### 2. Publish auto-register — `POST /api/mediamtx/notify`
`runOnReady` calls this when a stream goes live: upsert a `VideoStream` row
(alias = path, protocol = the gateway's HLS/WebRTC URL, lat/lon from the
publishing EUD's last presence if known) and emit the `b-i-v` feed CoT so it
lands on every client's map. `runOnNotReady` (action=notReady) marks it offline
/ removes the pin. Guard with the hook secret.

### 3. Web player — WebRTC/HLS from the gateway
`VideoTool.jsx`: for `rtsp`/`rtmp` feeds, point `StreamPlayer` at the gateway
instead of the "plays in ATAK/VLC" message:
- WebRTC via WHEP `https://tak.mattronix.nl/whep/<path>` (sub-second), with an
  HLS fallback `https://tak.mattronix.nl/hls/<path>/index.m3u8` (hls.js, already
  bundled). Keep the current handoff as the fallback when the gateway is down —
  so this degrades gracefully and can't regress today's behaviour.
- Add `rtsp`/`rtmp` to `BROWSER_PLAYABLE` only once the gateway URL resolves.

### 4. nginx (host, tak.home) — proxy the gateway web endpoints
Add to the host nginx (NOT in repo): `location /whep/ → mediamtx:8889`,
`location /hls/ → mediamtx:8888`, both with the bearer forwarded; WebRTC also
needs UDP 8189 reachable (firewall) for ICE, or force TCP via
`webrtcICEServers`/TURN if UDP is blocked.

### 5. Publish from ATAK / operators
Document the publish URL + credentials: `rtsp://<user>:<streamkey>@tak.mattronix.nl:8554/<callsign>`.
ATAK's video "Add/Stream" can push to it; the notify hook turns it into a map
feed automatically.

## Verify before calling done
- Container up, `/api/mediamtx/auth` 200/401 correct for publish & read.
- `ffmpeg` push to `rtsp://…:8554/test` → feed pin appears on the map; web
  player shows it over WebRTC; a second browser (read auth) also sees it.
- Recording toggle writes an mp4 the Recordings tab lists.
- Deny path: wrong password → 401, stream refused.
- Existing stack unaffected if the mediamtx container is stopped.

## Why staged, not shipped blind
This wires video into the live auth path of a tactical server and needs real
multi-component verification (auth hook, publish callback, WebRTC handshake,
nginx/ICE). The gateway container is additive and safe to add; the auth/publish
endpoints and web wiring should land + be verified as one reviewed unit.
