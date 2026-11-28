# Notification Bridge

> Plugin · `notify` · [Plugins](../PLUGINS.md)

Forwards operationally urgent CoT traffic out of the TAK net to ntfy, Telegram,
and/or a generic JSON webhook, so people who are not staring at a map still hear
about emergencies, geofence breaches, CasEvac requests, and watchlist chat.

## What it does

- Subscribes to the live CoT stream (`ICotBroker`) and inspects every event —
  it is an **egress bridge**: it consumes CoT and sends alerts to outside
  services, it never publishes CoT back into the net or to any channel.
- Forwards **emergency alerts** when the event type starts with `b-a-` (gated by
  `forwardAlerts`). If the uid starts with `GEOFENCE-` it is tagged as a
  `geofence` breach with title `Geofence breach`; otherwise it is an `alert`
  with title `EMERGENCY ({type})`. The body is `{callsign or uid} at {lat, lon}`
  plus the CoT `remarks` text when present.
- Forwards **CasEvac requests** when the type starts with `b-r-f-h-c` (gated by
  `forwardCasevac`), as kind `casevac`, title `CasEvac request`.
- Forwards **GeoChat** (`b-t-f`) whose `remarks` begin with any configured
  prefix (default `WATCHLIST:`, the prefix the Watchlist plugin emits), as kind
  `chat`, title `TAK net`. Chat with no remarks or no matching prefix is ignored.
- **Per-source cooldown**: the same `kind:uid` repeating inside the window
  (default 60s) is suppressed, so position-updating alerts do not spam. The
  dedup table is capped at 2000 entries and prunes rows older than an hour.
- **ntfy** delivery POSTs the body as `text/plain` with a `Title` header, a
  `Priority` header (`high` for everything except chat, which is `default`), and
  a `Tags` header per kind: `warning` (geofence), `rotating_light` (alert),
  `ambulance` (casevac), `speech_balloon` (chat).
- **Telegram** delivery calls the bot `sendMessage` API with text `[{title}] {text}`.
- **Webhook** delivery POSTs JSON: `{ kind, title, text, uid, callsign, lat, lon, time }`.
- Tracks status shown on the settings page: `forwarded`/`failed` counts,
  `lastForwardAt`, `lastMessage`, `lastError`, and the list of active `sinks`.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| ntfy topic URL | `ntfyUrl` | text | Full topic URL on ntfy.sh or a self-hosted ntfy. Empty = that sink disabled. |
| Telegram bot token | `telegramBotToken` | password | Bot token from @BotFather. Empty = Telegram disabled. |
| Telegram chat id | `telegramChatId` | text | Group/channel/user id the bot posts to (needed alongside the token). |
| Webhook URL | `webhookUrl` | text | Receives the JSON alert payload. Empty = webhook disabled. |
| Forward emergency alerts | `forwardAlerts` | boolean | Forward `b-a-*` alerts incl. geofence breaches. Default `true`. |
| Forward CasEvac requests | `forwardCasevac` | boolean | Forward `b-r-f-h-c` CasEvac events. Default `true`. |
| Forward chat starting with | `chatPrefixes` | textarea | GeoChat prefixes to forward, one per line. Default `WATCHLIST:`. |
| Per-source cooldown (seconds) | `cooldownSeconds` | number | Suppress repeat alerts from the same uid within this window. Default `60`. |

**At least one delivery sink is required to do anything.** There is no demo or
keyless fallback: if `ntfyUrl`, the Telegram token + chat id pair, and
`webhookUrl` are all empty, the plugin subscribes but drops every event. A sink
counts as configured only when its field(s) are filled.

## How it works

On enable, `StartAsync` spawns a background task that subscribes to the CoT
broker and processes each envelope. Early-outs keep it cheap: if no sink is
configured it returns immediately; non-matching types are skipped; the cooldown
drops repeats. Matching events are fanned out to every configured sink
independently (one failing sink does not block the others), each over a shared
`HttpClient` with a 15-second timeout. A forward counts as successful if any
sink accepted it; per-sink failures are logged and surfaced in `lastError`.
`StopAsync` cancels the loop, waits up to 5 seconds for it to drain, and clears
the cooldown table.

Like all FT-TAK plugins, Notification Bridge **ships disabled** — an admin
enables it from the Plugins console and fills in at least one sink. Note that
these notifications leave the TAK net: anyone subscribed to the ntfy topic,
Telegram chat, or webhook endpoint receives the alert text, callsign, and
coordinates, so point them at a trusted, access-controlled destination.

## Related

- [Plugins](../PLUGINS.md) — plugin system overview and lifecycle
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — writing your own
- [Watchlist](./watchlist.md) — emits the `WATCHLIST:` chat this bridge forwards
