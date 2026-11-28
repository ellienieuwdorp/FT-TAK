# Chat Bridge (Telegram)

> Plugin · `chat-bridge` · [Plugins](../PLUGINS.md)

Mirrors the **All Chat Rooms** GeoChat net into a Telegram group and back, so the
TOC can read and join net traffic from a phone without ATAK open. Direct messages
are never touched — only the broadcast net crosses the bridge.

## What it does

- **TAK → Telegram.** Subscribes to the live CoT stream and, for every GeoChat
  (`b-t-f`) posted to the **All Chat Rooms** room, sends the Telegram group a
  `sender: text` line (sender = the CoT callsign, else its uid, else `net`).
- **Telegram → TAK.** Long-polls the Telegram Bot API for group messages and
  republishes each as a GeoChat (`b-t-f`, built by `CotFactory.BuildGeoChat`) on
  the **All Chat Rooms** net, so every ATAK/iTAK/web client sees it.
- **Broadcast only.** Non-"All Chat Rooms" traffic (i.e. GeoChat DMs) is skipped
  in both directions — private threads stay private.
- **No echo loops.** Outbound skips its own `plugin:chatbridge` source and any
  sender whose uid starts with `TG-`; inbound skips the configured group's own
  bot posts (`is_bot`).
- **Telegram identity on the net.** A Telegram sender appears as the callsign
  `Name (TG)` with the synthetic uid `TG-<telegramUserId>` (name = Telegram
  `first_name`, else `username`, else `Telegram`).
- **Reaches everyone.** Inbound messages are ingested to all channels plus the
  anonymous group (`__ANON__`), so no net participant misses them.
- **Each direction toggles independently** via the two boolean settings; it sits
  idle until both a bot token and a chat id are set (no demo/keyless mode).
- **Live status** (shown on the settings page): polling on/off, counts bridged
  each way, last-bridged timestamp, last error.

## Settings

| Setting | Key | Type | What it does |
|---|---|---|---|
| Telegram bot token | `telegramBotToken` | password | Bot token from @BotFather. **Required** — the bot must be a member of the group. |
| Telegram chat id | `telegramChatId` | text | The group's chat id (e.g. `-1001234567890`). **Required** — only this group is read/written. |
| TAK → Telegram | `takToTelegram` | boolean | Mirror net GeoChat out to the group. Default `true`. |
| Telegram → TAK | `telegramToTak` | boolean | Republish group messages onto the net. Default `true`. |

Both the bot token and the chat id are **required to function**: with either
blank the plugin stays idle. There is no demo or keyless fallback.

## How it works

`StartAsync` spawns two long-running loops and returns immediately; `StopAsync`
cancels them and waits up to 5s each.

- **Outbound loop** reads the `ICotBroker` subscription envelope stream, filters
  to broadcast GeoChat, and `POST`s each to Telegram `sendMessage`.
- **Inbound loop** calls `getUpdates` with a 25s long-poll (`allowed_updates=["message"]`,
  tracking `offset`), then ingests each message through
  `ICommandHandler<IngestCotCommand, IngestResult>` under the `plugin:chatbridge` source. On a
  poll failure it backs off 1s → doubling → 60s, resetting on the next success;
  while unconfigured or with Telegram → TAK off it idles, re-checking every 10s.

Because inbound traffic is published to **every channel plus `__ANON__`**,
anything typed in the Telegram group is visible to all net participants —
treat the Telegram group as a public extension of the net, not a side channel.

The plugin **ships disabled** (like all FT-TAK plugins); an admin enables it from
the **Plugins** console and sets the token and chat id on its settings page.

## Related

- [Plugins](../PLUGINS.md) — the plugin system overview and lifecycle
- [Plugin development](../PLUGIN-DEVELOPMENT.md) — writing your own
- [Claude Assistant](./claude-assistant.md) — another All Chat Rooms participant
- [Notify](./notify.md) — the outbound notification bridge
