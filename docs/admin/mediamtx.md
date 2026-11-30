# MediaMTX Manager

> Admin console → **MediaMTX** — `/admin/mediamtx`

![MediaMTX Manager](../screenshots/admin/mediamtx.png)

The MediaMTX Manager runs FT-TAK's **video gateway**: an integrated media server
that takes live video **in** (RTSP / RTMP, published by ATAK devices, IP cameras
or any encoder) and serves it **out** to the browser (HLS) and to native clients
(RTSP) — all authorized by **FT-TAK accounts**, with live streams appearing
automatically as video feeds on the map and in the Video tool.

Everything runs inside the FT-TAK container stack (an added `mediamtx` service);
there is no separate video server to administer and no second user list.

## What you can do

- **See the live streams** — every path currently on the gateway with its state
  (`LIVE` / `IDLE`), source type, viewer count and bytes received, refreshing
  every few seconds.
- **Sync live streams to feeds** — on by default: a stream published to the
  gateway auto-registers as a video feed (and auto-removes when the stream
  ends), so the Video list only ever shows what is actually streaming.
- **Auto-publish new feeds to clients** — broadcast a newly-live, positioned
  feed to every TAK client on the chosen **broadcast channel**, so a camera a
  device puts up is instantly on everyone's map.
- **Record all streams** — every live stream is recorded on the server. Files
  land in the recordings folder and are played / downloaded / deleted from the
  Video tool's **Recordings** tab and the **Video Recordings** page
  (`/admin/recordings`).

## Publishing a stream

Publish with **any FT-TAK account** (the same username and password you log in
with) — the gateway authorizes every publish and read against FT-TAK:

```
rtsp://<user>:<password>@<your-host>:8554/<name>
```

ATAK's video sharing, `ffmpeg`, OBS or an IP camera can publish to that URL.
The `<name>` becomes the feed/path name. A bad password is refused.

## Watching

- **In the browser** — open the feed in the Video tool (it plays over the
  gateway's HLS, same-origin and session-gated) or lay several out in the
  **Video Wall** (`/wall`, opened from the Video tool's **⧉ Wall** button): a
  CCTV/NVR grid with a 1×1–4×4 layout, per-cell right-click menu (fullscreen,
  reload, mute, copy URL, hide) and a settings panel with a per-feed show/hide
  checklist and the *auto-add new feeds* toggle.
- **In ATAK / VLC** — use the raw RTSP URL (Copy stream URL on the feed).

## How it works

- `POST /api/mediamtx/auth` — the gateway's auth hook; allows a publish/read
  only for a valid, enabled FT-TAK account. Registering the feed happens here on
  a successful publish.
- A background sync service polls the gateway's control API and keeps the feed
  list in step with the live paths (register / remove), and auto-publishes to
  the channel when enabled.
- Browser HLS is proxied by the web container's nginx at `/hls/`, gated by the
  FT-TAK session (`auth_request` → `/api/mediamtx/validate`); the gateway's HLS
  port is internal only, so that proxy is the single browser read path.

## API

| Method | Path | Purpose |
|---|---|---|
| GET | /api/mediamtx/paths | Live streams on the gateway (admin) |
| GET/PUT | /api/mediamtx/settings | `{ enabled, autoPublish, channel, record }` (admin) |
| POST | /api/mediamtx/auth | Gateway auth hook (publish/read) |
| GET | /api/videos/recordings | Recorded files |

Settings changes are audited as `mediamtx.settings`; publishes/reads and
online/offline transitions as `auth.*` and `video.online` / `video.offline`.
