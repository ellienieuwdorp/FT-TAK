# Claude Assistant

> Plugin · `claude-assistant` · [Plugins](../PLUGINS.md)

A synthetic "Claude" EUD that shows up in the contacts roster and answers GeoChat
through the Anthropic API — direct messages and `@claude` mentions — and, for
administrators, can place markers, draw shapes and make server changes on request.

## What it does

- **Appears as a contact.** Every 75 s it publishes a presence CoT (`a-f-G-U-C`,
  uid `FT-TAK-CLAUDE`, `how="m-g"`, 5-minute stale) with a `<contact callsign>`
  endpoint `*:-1:stcp`, so ATAK/iTAK/WinTAK and the web client see a messageable
  contact. The marker sits at the configured lat/lon and uses the configured team
  colour. It announces even with no API key set.
- **Answers GeoChat.** It subscribes to the CoT bus and reacts to `b-t-f`
  messages. A message is treated as a direct message when its `<marti><dest>`,
  `__chat/@id` or chatroom resolves to the assistant's uid or callsign; in **All
  Chat Rooms** it replies when the text contains the trigger word (default
  `@claude`). It skips its own traffic (`SourceId` `plugin:claude`, uid
  `FT-TAK-CLAUDE`).
- **Replies over GeoChat** (`b-t-f`). DM answers are addressed back to the
  sender's callsign/uid; all-chat answers broadcast to All Chat Rooms. Replies are
  trimmed to 4000 characters.
- **Remembers context.** Per-conversation history is kept in memory (DM keyed by
  sender, all-chat shared), capped at `historyTurns` exchanges; each conversation
  is serialised so replies don't interleave.
- **Runs tools.** The model drives a tool loop (up to 6 rounds). Open to everyone:
  `geocode`, `find_places` (both via OpenStreetMap Nominatim), `find_on_map`
  (searches every live/stale object on the board), `list_online_devices`,
  `list_channels`, `list_missions`, `get_server_settings`. **Administrator only:**
  `place_marker`, `remove_marker`, `draw_shape`, `draw_circle`, `create_channel`,
  `create_mission`, `add_to_mission`, `remove_from_mission`, `list_users`,
  `list_user_channels`, `assign_channel`, `remove_channel_assignment`,
  `add_user_to_group`. When `enableWebSearch` is on it adds Anthropic's
  server-side `web_search` and `web_fetch`.
- **Emits map objects.** `place_marker` writes `a-f/h/n/u-G` markers
  (uid `CLAUDE-MARKER-…`); `draw_shape`/`draw_circle` write shapes
  (uid `CLAUDE-SHAPE-…`); `remove_marker` sends a delete tasking. All map output,
  the presence beacon and chat replies are ingested into every configured channel
  plus `__ANON__`, so channel-scoped clients always reach the assistant.
- **No key, no answers.** Unconfigured DMs get a one-line setup hint; API errors
  reply `(Claude is unavailable: …)`.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| Anthropic API key | `apiKey` | password | Enables answering. **Required** — the contact appears without it, but it only replies with a setup hint until a key is set. |
| Model | `model` | text | Model id (default `claude-opus-4-8`). |
| Callsign | `callsign` | text | Contact name shown in TAK clients (default `Claude`). |
| All-chat trigger | `triggerWord` | text | Word that makes it answer in All Chat Rooms (default `@claude`). DMs always answer. |
| System prompt | `systemPrompt` | textarea | Base instructions prepended to the generated capability/authority prompt. |
| Web search & fetch | `enableWebSearch` | boolean | Adds Anthropic's server-side web tools (default on). |
| Allow admin actions | `allowAdminActions` | boolean | Enables the change tools for admins (default on). |
| Team colour | `team` | text | Presence marker team (default `Cyan`). |
| Marker latitude | `latitude` | number | Where the contact's marker sits (default 0). |
| Marker longitude | `longitude` | number | (default 0). |
| Max reply tokens | `maxTokens` | number | Clamped 256–8192 (default 2048). |
| Remembered turns | `historyTurns` | number | History depth per conversation, clamped 1–50 (default 12). |
| Answer mentions in All Chat | `replyInAllChat` | boolean | Toggle trigger-word replies (default on). |

## How it works

The plugin ships **disabled**; an admin enables it under **Plugins → Claude
Assistant**. On start it runs two loops: a presence loop (re-announces the EUD
every 75 s) and a chat loop (subscribes to the CoT broker and classifies each
`b-t-f` message). Matching messages are answered off-thread so the bus subscription
never blocks, and the cached Anthropic client is rebuilt whenever the key changes.

For each reply it resolves the sender to an account — web senders carry their
username in the uid (`FT-TAK-WEB-<user>`), devices resolve through the EUD↔user
binding — and treats them as an administrator only when that account is enabled
with role `administrator` (cached 60 s). The change tools refuse unless the sender
is an admin **and** `allowAdminActions` is on; the model is told, per message,
exactly which tools it may use. Marker/shape/circle actions report the uid they
created so the model can cite it or attach it to a mission.

Operator notes: answers (and markers the assistant places) land for **everyone on
every channel** — this is not a private assistant. A valid Anthropic API key is
required before it answers, `web_search`/`web_fetch` run server-side at Anthropic,
and admin-gated changes mutate real server state (channels, missions, user
subscriptions) live.

## Related

- [Plugins](../PLUGINS.md) — the plugin system overview and `.zip` bundle format
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — building your own plugin
- [Chat Bridge](./chat-bridge.md) — relays GeoChat to external chat services
- [AIS Vessel Feed](./ais.md) — the other built-in default plugin
