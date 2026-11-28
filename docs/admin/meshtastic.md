# Meshtastic

> Admin console → **Meshtastic** — `/admin/meshtastic`

Meshtastic is an open LoRa mesh-radio network; a channel (name, pre-shared key,
modem/LoRa settings) is shared between radios as a `https://meshtastic.org/e/#…`
URL. This page keeps the server's registry of those channel definitions — paste
a share URL to decode and store its channels, and mint fresh PSKs (pre-shared
keys) for new channels. The API surface is OTS-compatible (the same
`/api/meshtastic` routes OpenTAKServer exposes).

![Meshtastic](../screenshots/admin/meshtastic.png)

## What you can do

- **Add channels from a share URL.** Paste a `https://meshtastic.org/e/#…`
  URL; the server decodes the fragment as a Meshtastic ChannelSet and stores
  one entry per channel it contains, so a multi-channel URL becomes several
  rows. Channel names come from the decoded payload — the form's optional
  Name field is not applied when a URL is submitted.
- **Review stored channels** (the table loads the first 50): name, modem
  preset, LoRa region, PSK (truncated, hover for the full value; an
  "unencrypted" chip when the channel has no PSK), uplink/downlink flags, and
  the canonical share URL with a copy button.
- **Generate a PSK.** One click mints a random 32-byte pre-shared key as
  urlsafe base64. Nothing is stored server-side — copy it straight into your
  Meshtastic channel settings.
- **Delete a channel** (with a confirm dialog), addressed by its canonical URL.

## Share URLs and canonical storage

The fragment after the last `#` of a share URL is a urlsafe-base64 protobuf
ChannelSet: a list of channels plus one LoRa config shared by all of them. The
server never stores the URL you submitted — each decoded channel is re-encoded,
together with the shared LoRa config, into its own single-channel
`https://meshtastic.org/e/#…` URL. That canonical URL is the row's identity:
creating a channel whose canonical URL already exists is silently skipped (the
request still succeeds), and deletion matches on the exact canonical URL shown
in the table.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/meshtastic/channel` | List channels in the OTS paginated envelope (`results` array); exact-match `id`/`name`/`url` filters and `sort_by`/`sort_direction` sorting. |
| POST | `/api/meshtastic/channel` | Add channel(s) — `{ url }` decodes a share URL into one row per channel; without `url`, raw channel fields build a single channel. Returns `{ success, url }`. |
| DELETE | `/api/meshtastic/channel?url=…` | Delete the channel with that exact canonical URL. |
| GET | `/api/meshtastic/generate_psk` | Returns `{ success, psk }` — a fresh random 32-byte urlsafe-base64 PSK; never stored. |

All endpoints require an authenticated caller — a session bearer token or an
`ftk_` API key — but, matching OTS, none of them require the `administrator`
role.

## Related

- [EUDs](./euds.md) — the connected ATAK/iTAK devices (End User Devices) whose
  OTS-compat listing carries the Meshtastic columns.
- [API Keys](./api-keys.md) — mint `ftk_` keys that can drive these routes.
- [Dashboard](./dashboard.md) — server status at a glance.
