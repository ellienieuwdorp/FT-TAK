# Built-in Plugins

FT-TAK ships a set of built-in plugins on top of the [plugin system](../PLUGINS.md).
Each registers through the same typed SDK — settings schema, scheduled jobs, CoT
ingest filters and HTTP endpoints — and can be enabled, configured, disabled or
removed from **Admin → Plugins**. You can also upload your own as a `.zip`
(see [plugin development](../PLUGIN-DEVELOPMENT.md)).

Each plugin below has a deep-dive page with its behaviour, settings and the CoT
it emits.

### Feeds

| Plugin | What it does |
| --- | --- |
| [ADS-B Aircraft Feed](./adsb.md) | Creates the `_ADS-B_` channel and publishes live aircraft as CoT air tracks from a receiver, public API, or demo traffic. |
| [AIS Vessel Feed](./ais.md) | Streams live aisstream.io ship positions into the `_AIS_` channel as surface-track CoT; keyless demo mode. |

### AI

| Plugin | What it does |
| --- | --- |
| [Claude Assistant](./claude-assistant.md) | A messageable Claude EUD: answers GeoChat DMs and `@claude` mentions, runs web search, and lets admins edit the map. |
| [Intel Summarizer (SITREP)](./sitrep.md) | Scheduled Claude digest of recent chat, alerts and tracks, posted as a shared note (and optionally to chat). |

### Alerting & bridges

| Plugin | What it does |
| --- | --- |
| [Watchlist](./watchlist.md) | Broadcasts a GeoChat net alert when a watched uid/callsign appears on the board or goes stale (dead-man alerting). |
| [Notification Bridge](./notify.md) | Forwards emergency alerts, geofence breaches, CasEvac and watchlist chat out to ntfy, Telegram and webhooks. |
| [Chat Bridge (Telegram)](./chat-bridge.md) | Mirrors the All Chat Rooms GeoChat net into a Telegram group and back — net traffic without ATAK open. |

### Ingest filters

| Plugin | What it does |
| --- | --- |
| [Focus Area](./focus-area.md) | Server-wide geographic gate: drops track events outside your area of operations at ingest, including AIS/ADS-B feeds. |

---

See [PLUGINS.md](../PLUGINS.md) for the plugin-system overview (lifecycle, upload,
settings schema, scheduled jobs, CoT filters) and
[PLUGIN-DEVELOPMENT.md](../PLUGIN-DEVELOPMENT.md) to build your own.
