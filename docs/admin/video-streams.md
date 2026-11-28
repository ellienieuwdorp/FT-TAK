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
  fields: port (server default 8554), path, rover port, and an "RTSP reliable
  (TCP)" flag that tells ATAK to pull the stream over TCP instead of UDP.
- **Copy a stream URL** to the clipboard from its table row — the handoff path
  for protocols a browser can't play.
- **Preview browser-playable streams inline.** HLS and HTTPS feeds get a
  **Play** button that opens an inline `<video>` player on the page. RTSP and
  RTMP can't play in a browser, so those rows show "Plays in ATAK / VLC"
  instead.
- **Delete a stream** (with a confirmation prompt). It disappears from ATAK's
  video list on the clients' next refresh.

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
| POST | `/api/videos` | Register a stream — `{ alias, address, protocol?, port?, path?, roverPort?, rtspReliable? }`; alias and address are required. |
| DELETE | `/api/videos/{id}` | Delete a stream; 404 if the id is unknown. |
| GET/POST | `/Marti/vcm` | Device-facing: the `<videoConnections>` XML ATAK loads its video list from. |

The `/api/videos` endpoints require a bearer token or `ftk_` API key and are
available to any authenticated user — stream registration is an operator
surface, not admin-gated. `/Marti/vcm` sits outside the web bearer gate; it is
the TAK-client-facing endpoint.

## Related

- [Video Recordings](./video-recordings.md) — play back recordings the media server saved to disk.
- [EUDs](./euds.md) — the connected devices that consume these feeds.
- [Network](./network.md) — the listeners TAK clients reach the server on.
