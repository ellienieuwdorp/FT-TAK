# Device Profiles

> Admin console → **Device Profiles** — `/admin/profiles`

Device profiles are ATAK preference entries the server pushes to EUDs (End User
Devices — the phones/tablets running ATAK). FT-TAK bundles them into a
mission-package zip that devices fetch right after certificate enrollment and/or
on every connection, so an admin reaches for this page to configure the whole
fleet — or one group, or one device — without touching handsets.

![Device Profiles](../screenshots/admin/device-profiles.png)

## What you can do

- **Create, edit and delete preference entries** — key, value, and value class
  (String or Boolean, the two classes the form offers).
- **Scope delivery**: all devices, a single device by its EUD UID, or members of
  one or more Access Control groups (matching any listed group is enough).
- **Set a priority** from 0–1000 (default 500). When several entries define the
  same key, lower wins — priority 0 beats everything.
- **Choose when an entry applies**: at enrollment, on every connection, or both;
  an entry can also be kept but marked inactive.
- **Preview delivery as a device**: pick a user (or anonymous) and an optional
  device UID, and see the resolved groups plus exactly which entries the
  enrollment and connection profiles would deliver — overridden entries are
  shown struck through with the winner marked *delivered*.
- **Export** the full set as a JSON download, and **import** either a JSON
  backup or a raw ATAK `preference.pref` XML — adding to or replacing the
  existing set (the page asks which).

## How delivery works

ATAK fetches `GET /Marti/api/tls/profile/enrollment` right after certificate
enrollment and `GET /Marti/api/device/profile/connection?syncSecago=&clientUid=`
on connect (these device-facing routes sit outside the `/api` auth gate). The
response is a mission-package zip containing:

- `preference.pref` — fixed update-server wiring (update server URL, truststore
  location, channels enablement) followed by your matching entries,
- the CA truststore (`truststore-root.p12`),
- any APKs flagged *install on enrollment* / *install on connection* on the
  **Packages** page,
- on enrollment only: the server's map sources, so a fresh ATAK imports the
  same imagery the web map uses.

The caller's identity is resolved from the TLS client-certificate CN, falling
back to the HTTP Basic username, then to the recorded owner of the `clientUid`
EUD. Unknown callers belong to no group, so only "all devices" entries apply.

Matching entries are ordered by priority (ascending), then specificity
(device > group > all), then newest publish time — and each preference key is
emitted once, first occurrence wins. The fixed system keys (update-server
wiring, channels flags) are always injected server-side: profiles cannot
override them and the importer silently skips them.

Two details worth knowing:

- **Device-UID entries only ship on connection.** The enrollment profile
  excludes device-scoped entries, because enrollment carries no device UID.
- **`syncSecago` filters the connection profile** to entries (and APKs)
  published within the last N seconds, so reconnecting devices only pull what
  changed. Editing an entry refreshes its publish time.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/profiles` | List all profile entries, ordered by preference key. |
| POST | `/api/profiles` | Create an entry. `preferenceKey` is required; defaults: String class, enrollment on, connection off, active, priority 500. |
| PUT | `/api/profiles/{id}` | Update an entry (partial body OK); refreshes its publish time. 404 if unknown. |
| DELETE | `/api/profiles/{id}` | Delete an entry. 404 if unknown. |
| GET | `/api/profiles/preview?username=&clientUid=` | Resolve which entries that user/device would receive, per mode, each tagged with scope, priority and whether it wins its key. |
| GET | `/api/profiles/export` | Full profile set as `{ exportedAt, profiles }` JSON. |
| POST | `/api/profiles/import` | Import `{ profiles: […], replace }` JSON or `{ pref: "<preferences>…", replace }` XML; returns `{ imported, replaced }`. Protected system keys are skipped. |

All endpoints sit behind the `/api` auth gate and accept a bearer token or an
`ftk_` API key; they are not additionally restricted to the administrator role,
so any authenticated user can read and modify profiles. (The page also reads
`GET /api/teams` and `GET /api/users` to populate the group checkboxes and the
preview user list.)

## Related

- [Packages](./packages.md) — APKs flagged for install ride along in the profile zip.
- [Access Control](./access-control.md) — the people-groups profile targeting uses.
- [EUDs](./euds.md) — device UIDs and recorded owners used for device-scoped entries.
- [Map Sources](./map-sources.md) — imagery definitions bundled into the enrollment profile.
