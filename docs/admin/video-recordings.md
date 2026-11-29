# Video Recordings

> Admin console → **Video Recordings** — `/admin/recordings`

The Video Recordings page lists the video files saved under the server's
recordings directory and plays them back in the browser. Reach for it when you
want to review footage captured from a registered stream — for example segments
a MediaMTX media server (the component that can host the actual RTSP/HLS feeds
for FT-TAK's [video streams](./video-streams.md)) has written to disk.

![Video Recordings](../screenshots/admin/video-recordings.png)

## What you can do

- **See every stored recording** — on load the page fetches
  `GET /api/videos/recordings`, which scans `<data-dir>/videos/recordings`
  recursively for `.mp4`, `.ts` and `.mkv` files and returns them newest-first
  (by file modification time). The panel header shows the total count; an
  empty directory shows *No recordings stored.*
- **Read each file's metadata** — every row shows the file name (falling back
  to its relative path), a human-readable size, and the recorded-at timestamp
  (the file's last-write time).
- **Play a recording inline** — each row has a **Load player** button. Nothing
  is downloaded until you click it, so a long list stays cheap. Clicking
  fetches the file and plays it in an inline HTML `<video>` element with
  standard controls.
- **Get a clear failure signal** — if the fetch fails, the row shows
  *Could not load this recording.* instead of a broken player.

## How playback works

The recording endpoint sits behind the same bearer-token gate as the rest of
the API, so the page cannot simply point a `<video src>` at the URL — a plain
media request carries no `Authorization` header. Instead it fetches the file
as an authenticated blob and plays it from a browser object URL, which is
revoked when the row unmounts to free memory. Blobs are loaded on demand, one
click per row, rather than eagerly for the whole list.

For scripted or external players the endpoint itself is friendlier: it serves
files as `video/mp4` with HTTP range requests enabled, so a client that can
send the bearer token (or an API key header) can seek without downloading the
whole file.

Files appear when something (typically MediaMTX) writes them into
`<data-dir>/videos/recordings`. Rows offer **Download** (authenticated
object-URL download) and **Delete** (removes the file from disk, with a
confirmation prompt); there is no upload or rename. The operator map's Video
tool has a matching Recordings tab with the same play/download/delete actions.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/videos/recordings` | List stored recordings, newest-first: `[{ name, path, sizeBytes, recordedAt }]`. `path` is relative to the recordings directory; returns `[]` when the directory does not exist. |
| GET | `/api/videos/recordings/{path}` | Serve one recording as `video/mp4` with range-request support. The path is contained to the recordings directory (traversal attempts and missing files get 404). |
| DELETE | `/api/videos/recordings/{path}` | Delete one recording from disk (same containment guard). Returns `{ deleted }` and records an audit entry. |

All three endpoints require a valid bearer token or `ftk_` API key. They are
available to any authenticated user, not only administrators — only the console
navigation places the page under the admin area (video is an operator surface,
like markers and missions).

## Related

- [Video Streams](./video-streams.md) — register the live RTSP/HLS feeds these recordings come from
- [API Keys](./api-keys.md) — mint an `ftk_` key to fetch recordings from scripts or external players
- [Logs](./logs.md) — first stop when a recording fails to load
