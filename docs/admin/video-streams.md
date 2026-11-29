# Video Streams

> Admin console → **Video Streams** — `/admin/videos`

Video Streams registers video feeds — cameras, UAS/drone downlinks, any
RTSP/RTMP/HLS/HTTPS source — so they appear automatically in ATAK's video
manager. FT-TAK stores only the connection metadata (a separate media server
such as MediaMTX hosts the actual stream); reach for this page when a new
camera or drone feed should show up on every EUD (End User Device — ATAK/iTAK
client) without each operator typing a URL.

![Video Streams](../screenshots/admin/video-streams.png)

## What you can do

- **See every registered stream** with its alias, protocol, assembled playback
  URL (`protocol://address:port/path`), and an active/idle chip. Only *active*
  streams are published to ATAK.
- **Register a stream.** Alias and address (host/IP, no scheme) are required;
  protocol is a choice of RTSP, RTMP, HLS, or HTTPS (default RTSP). Optional
  fields: port (server default 8554), path, rover port, network timeout, buffer
  time, an "RTSP reliable (TCP)" flag that tells ATAK to pull the stream over
  TCP instead of UDP, and an optional latitude/longitude.
- **Edit a stream in place** — every field, including toggling it
  active/idle from the table's chip. Only *active* streams are published to
  ATAK.
- **Position a stream on the map.** A stream with a latitude/longitude (set
  here or picked on the operator map) is also published as a `b-i-v` video CoT
  marker, so a camera icon appears on the operator web map and on every ATAK
  map, carrying the feed's `__video`/ConnectionEntry detail.
- **Copy a stream URL** to the clipboard from its table row — the handoff path
  for protocols a browser can't play.
- **Preview browser-playable streams inline.** HLS and HTTPS feeds get a
  **Play** button that opens an inline `<video>` player on the page. RTSP and
  RTMP can't play in a browser, so those rows show "Plays in ATAK / VLC"
  instead. (The operator map's Video tool additionally plays HLS in
  Chrome/Firefox via hls.js.)
- **Delete a stream** (with a confirmation prompt). It disappears from ATAK's
  video list on the clients' next refresh, and its map marker is retired with a
  `t-x-d-d` delete tasking.

## Operator map surface

The operator map has a matching **Video tool** (▶ in the left tool rail): feed
list and recordings browser on the left, an editor docked on the right, plus
map integration — right-click → **Place video feed here**, camera markers with
a right-click menu (Watch / Broadcast / Send to… / Add to mission / Edit /
Delete), and a **Video** tab in the right-hand roster. Feeds can be broadcast
to all TAK clients, sent to one contact, scoped to specific channels, or
attached to a mission (subscribed ATAKs pick the feed up through the normal
mission change feed).

## How feeds reach ATAK

ATAK's video manager fetches its feed list from the server's Marti video
connection manager, `/Marti/vcm`, which returns a `<videoConnections>` XML
document listing every active registered stream (uid, alias, address, path,
protocol, port, rover port, RTSP-reliable flag, network timeout, buffer time).
Registering a stream here is all it takes — there is no push step. Streams are
persisted in a JSON file under the server data directory
(`videos/streams.json`).

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/videos` | List registered streams, ordered by alias. |
| POST | `/api/videos` | Register a stream — `{ alias, address, protocol?, port?, path?, roverPort?, rtspReliable?, networkTimeout?, bufferTime?, lat?, lon?, active? }`; alias and address are required. |
| PUT | `/api/videos/{id}` | Edit in place — same body, absent/null fields keep their value; `clearPosition: true` takes the feed off the map. Position/active transitions keep the CoT marker in sync. |
| DELETE | `/api/videos/{id}` | Delete a stream; 404 if the id is unknown. Retires the CoT marker (`t-x-d-d` + store purge). |
| POST | `/api/videos/{id}/send` | Share over CoT — `{}` broadcasts to every TAK client, `{ callsign }` targets one contact, `{ channels: […] }` scopes to channels. Returns `{ uid, sentTo }`. |
| POST | `/api/videos/{id}/mission` | Attach the feed to a mission (name or id) — persists the feed CoT first so subscribers can resolve it, then journals ADD_CONTENT and notifies subscribers. |
| GET/POST | `/Marti/vcm` | Device-facing: the `<videoConnections>` XML ATAK loads its video list from. A POST body from an mTLS client ("Add feed → send to server" in ATAK) is parsed and upserted into the registry, keyed by uid. |

The `/api/videos` endpoints require a bearer token or `ftk_` API key and are
available to any authenticated user — stream registration is an operator
surface, not admin-gated. `/Marti/vcm` sits outside the web bearer gate; it is
the TAK-client-facing endpoint — reads are anonymous, but the POST body is
honoured only when the connection's client certificate chains to the FT-TAK CA
(an enrolled device): the TLS listeners accept any presented certificate at the
handshake, so mere cert presence would not prove enrollment, and the plain web
port cannot be used to register feeds anonymously either way.

Feeds shared BY devices also arrive as CoT: any event carrying a
`__video`/ConnectionEntry detail is projected into the registry automatically
(uid-keyed upsert), so an ATAK-shared feed shows up in this page, `/Marti/vcm`,
and the operator map without manual registration.

## Related

- [Video Recordings](./video-recordings.md) — play back recordings the media server saved to disk.
- [EUDs](./euds.md) — the connected devices that consume these feeds.
- [Network](./network.md) — the listeners TAK clients reach the server on.
