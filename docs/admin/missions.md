# Missions

> Admin console → **Missions** — `/admin/missions`

Missions are TAK **Data Sync** feeds: named containers of map objects and files
that EUDs (End User Devices — ATAK/iTAK/WinTAK clients) subscribe to and keep
in sync. This page is the mission registry — reach for it to stand up a new
mission before an operation, fix a description, retag a mission's tool, or
retire a mission that is no longer needed. Missions created here are served to
EUDs through the standard Marti Data Sync API, so they appear in ATAK's mission
list immediately.

![Missions](../screenshots/admin/missions.png)

## What you can do

- **List all missions** in a table showing name, description, tool,
  creation time, and creator UID (the client UID that created the mission —
  missions created on this page have no creator UID).
- **Create a mission** with a name (required), an optional description, and a
  tool tag — `public` (the standard Data Sync tool ATAK lists) or `vbm`.
  The server trims the name, defaults the tool to `public`, and assigns a
  full UUID id (ATAK parses the mission GUID as a `java.util.UUID` and
  silently drops missions whose id is not one).
- **Edit a mission's description and tool.** The name is immutable: mission
  items and client subscriptions are keyed by name, so renaming would orphan
  them. The edit form therefore offers only the tool and description fields.
- **Delete a mission**, after a confirmation prompt warning that subscribed
  clients lose the feed.

## Mission content lives elsewhere

This page manages the mission records only. Adding or removing map objects
(CoT — Cursor on Target — events), photos, and files happens on the web map's
mission panel and in TAK clients; those writes go through the same change
journal as the Marti routes, so ATAK subscribers and the web map stay in sync
with each other. To see a mission's items, subscriber list, and change log,
open it on the map rather than here.

## On the operator roster

> Operator map → roster **Missions** tab

The map's right-hand roster has a **Missions** tab — the live, operator-facing
view of the same missions this page registers. Expand a mission there to work
its contents:

- **Map Items** sits under a collapsible header that is **collapsed by
  default**, so a mission with many markers no longer floods the panel. Click
  the header to expand it. Missions with more than five items also get a
  **search box** above the header that filters the item rows by callsign, UID,
  or type; typing into it auto-expands the section.
- **Right-click a photo or file** for a menu with **Download** (saves the file)
  and **Remove from mission** (detaches it after a confirm). Removal only
  unlinks the content from this mission — the shared, hash-addressed blob stays
  on disk because other missions or data packages may reference it.
  Left-clicking a photo tile or file row still downloads it directly.
- The roster **remembers which tab you had open** across a page refresh (stored
  locally per browser); if the saved tab no longer exists it falls back to
  Members.

On the roster's **Packages** tab, **right-click a data-package row** for the
same actions its inline buttons offer — show/hide its contents on the map,
download the package, edit its name/groups, or delete it. See
[Data Packages](./data-packages.md) for the packages themselves.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/missions` | List all missions. |
| GET | `/api/missions/{id}` | Fetch one mission by id; 404 if unknown. |
| POST | `/api/missions` | Create a mission (`{ name, description, tool }`). 400 `{ "error": "name is required" }` on a blank name; returns 201 with the mission. |
| PUT | `/api/missions/{id}` | Update description and/or tool. Name is immutable. |
| DELETE | `/api/missions/{id}` | Delete the mission; 204 on success, 404 if unknown. |
| POST | `/api/missions/{name}/restore` | Re-populate the map from the mission: re-ingest each item's CoT with fresh timestamps and its ORIGINAL channels (`{ uids: […] }` narrows it; empty = all). Items whose marker was deleted from the map restore from the attach-time CoT snapshot. Presence reports and `b-a-*` emergencies are skipped — restoring them would forge a device as live-now or re-raise an ended alert. Returns `{ restored, unrestorable, skipped }`. |
| DELETE | `/api/missions/{name}/contents/{hash}` | Detach a photo/file from the mission (the roster's right-click **Remove from mission**). The shared blob stays on disk; returns `{ removed }`. |
| GET | `/api/content/{hash}/download` | Download a hash-addressed mission photo/file (the roster's **Download** action and inline file/photo click). |

Deleting a marker from the map deliberately does **not** remove it from
missions — the mission keeps the uid. The operator roster's mission detail
lists those under **Removed from map** with per-item and restore-all buttons
(backed by the restore endpoint above). Items attached before snapshots existed
and since deleted have nothing left to rebuild from and are reported as
`unrestorable`.

All endpoints require an authenticated bearer token or API key. Mission routes
are an operator surface, so writes are deliberately **not** restricted to the
administrator role — any authenticated user can create, edit, or delete
missions.

## Related

- [Data Packages](./data-packages.md) — zipped file bundles pushed to EUDs, as
  opposed to live-syncing mission feeds.
- [EUDs](./euds.md) — the devices that subscribe to missions.
- [Dashboard](./dashboard.md) — includes the server-wide mission count.
- [Data Sync plan](../DATA-SYNC-PLAN.md) — design notes for the mission/Data
  Sync implementation.
