# FT-TAK — Feature List

Living backlog for the FT-TAK server + web client. Status is kept current as
work lands. Legend: ✅ done · 🔨 in progress · ⬜ planned.

## Transport & TAK wire protocol
- ✅ Plaintext CoT streaming listener (`:8087`)
- ✅ mTLS CoT streaming listener (`:8089`) with dev CA (server + client certs)
- ✅ XML CoT framing (`</event>` / `<auth>`), keep-alive ping/pong (`t-x-c-t`)
- ✅ TAK Protocol v1 negotiation (`t-x-takp-v/q/r`) + `0xbf`-framed `TakMessage` codec
- ✅ Shared `CotStreamConnection` driving every transport
- ✅ Periodic `t-x-takp-v` re-announcement (spec: once/minute until upgrade) + debug log for undecodable protobuf frames
- ✅ `<auth>` credential verification against Identity (same credentials as web login; `Tcp.RequireAuth` enforces disconnect-on-failure, default off)
- ⬜ UDP mesh (multicast `0xbf <ver> 0xbf`)

## Messaging & situational awareness
- ✅ CoT ingest → parse → persist → fan-out (CQRS `IngestCotCommand`)
- ✅ In-process fan-out broker (per-connection, no self-echo)
- ✅ Realtime push to web map over SignalR (`/hub/cot`)
- ✅ EUD presence (callsign, team, platform, last position, online window)
- ✅ GeoChat (All Chat Rooms): history API (`GET /api/chat` over the CoT journal) + web send (`POST /api/chat` → fan-out to ATAK/iTAK)
- ✅ Web-placed markers (`POST /api/markers` by affiliation) + delete via `t-x-d-d` force-delete tasking (`DELETE /api/markers/{uid}`)
- ⬜ GeoChat direct messages + per-team rooms
- ⬜ Range-bearing lines / CasEvac / alerts (typed CoT)
- ⬜ RabbitMQ-backed broker for multi-node

## Web client — mobile shell (≤640px)
- ✅ Phone layout is **Admin + Chat only — no map**: `useIsMobile` gates the `/` route so `Operator`/`TakMap` (WebGL) never mount on a phone; full-screen `MobileChat` (reuses the GeoChat pipeline, DM recipient picker, 16px inputs to stop iOS zoom) + a bottom tab bar (Chat ⇄ Admin, Admin tab admins-only); admin console reflows to a wrapping top nav; safe-area insets honored — deployed & served

## Web client — operator view (users)
- ✅ Live map (MapLibre, ESRI satellite) with affiliation-coloured EUD/CoT markers
- ✅ Members panel (live roster: callsign, GPS, online, last seen, battery)
- ✅ Markers panel
- ✅ Chat panel (pinned + read-only, "comms coming soon" state)
- ✅ Graceful map fallback + error boundary (no white-screen on WebGL failure)
- ✅ Frost logo in nav bar
- ✅ API-less world base map (darkened OpenStreetMap default) + Street/Satellite toggle
- 🔨 CloudTAK-inspired UX (github.com/dfpc-coe/CloudTAK) — richer layer/overlay UX
- ⬜ **ATAK-compatible map sources** (WMS/WMTS/XML map-source import, same sources as ATAK)
- ⬜ **Server-side tile cache / proxy** so map tiles are cached (offline-friendly)
- ✅ Click-to-place markers (affiliation picker), live chat panel (history + send), marker delete — web UI + backend APIs
- ✅ Shared operator notes (comms panel Notes channel): persisted `/api/notes` CRUD, author/admin-only edit+delete, 20s refresh poll, inline edit UI
- ✅ **Map Studio** (operator map right-side sheet + roster tab; also an admin page): draw a bbox or pick a region (type-to-filter combobox), queue a background Planetiler build (resumable, live progress heartbeat) → offline MBTiles that are ATAK-packageable; also builds the 3D-buildings vector packages
- ✅ **3D Buildings**: extruded OSM footprints with real heights, auto-on in 3D/3D+, draped over terrain + satellite, multi-select building packages, z13 extrusion gate, survives hard refresh — served from Map Studio buildings-only vector packages (`/api/mapstudio/tiles/{pkg}/{z}/{x}/{y}.pbf`)
- ✅ **3D buildings data packages for ATAK** (Map Studio `format:3dbuildings`): the sidecar extrudes OSM footprints into an **OGC 3D Tiles 1.1** tileset (glTF, ENU→ECEF, for a Cesium-capable TAK plugin) **plus** a flat height-attributed **KML/GeoJSON** footprint overlay (stock ATAK, no plugin), bundled as a downloadable TAK data package — Download or Publish-as-DataPackage (`/api/mapstudio/packages3d`, extruder `docker/buildings3d/buildings3d.py`)
- ✅ **3D+ map mode**: 2D ⇄ 3D ⇄ 3D+ toggle; 3D+ adds instanced three.js models for air (`a-.-A-`) and sea/surface (`a-.-S-`) tracks with altitude stems over the 3D-terrain view (2D-only operators never download the three.js chunk)
- ✅ **Topo basemap**: built-in topographic basemap + an offline/ATAK-packageable topo source, with "Save terrain offline" box-drag
- ✅ **My Devices** (comms Channels panel): list every EUD you own and tune each device's per-channel IN/OUT individually; one shared channel order; web session shown; `__ANON__` rendered as `_ANON_`
- ✅ Edit existing geofences (name / radius / trigger / active) — was create + delete only
- ✅ Comms panel remembers the selected tab (`fttak.comms.tab`); roster "Go To" follows the target's live position

## Scheduled jobs
- ✅ Job scheduler (`JobSchedulerService` + `JobRegistry`): per-minute pass runs enabled jobs whose interval elapsed; results/durations stamped on the job row
- ✅ Admin Schedules page: enable/disable, run-now, reschedule (interval + age threshold), last/next run display
- ✅ Seeded kinds: purge expired auth tokens (on by default, daily), purge old CoT events (keep latest per uid), purge stale EUDs — new kinds plug in as `IScheduledJobRunner`
- ✅ Plugin-registered jobs: `IPluginContext.RegisterScheduledJobAsync(PluginJobSpec, IPluginJobRunner)` seeds a Schedules row (kind `plugin:{id}:{job}`), host unregisters on plugin stop (row stays, not runnable); SITREP plugin now schedules through this — verified live incl. disable/re-enable lifecycle
- ⬜ Cron-style schedules (time-of-day) + run history beyond the last run
- ⬜ Per-session / per-mission map scoping

## Web client — admin console
Every menu item has a screenshotted guide in [docs/admin/](docs/admin/README.md).
- ✅ App shell: role-gated nav (admin vs user), nav search, Frost/TacSync theme, restart-pending banner
- ✅ [Dashboard](docs/admin/dashboard.md) — live stat tiles, CPU/memory/GC telemetry, fleet breakdown, EUD table, one-click connection packages
- ✅ [Missions](docs/admin/missions.md) — Data Sync mission registry (create/edit/delete; name immutable)
- ✅ [Federations](docs/admin/federations.md) — federation link records (create/edit/toggle/delete; live transport is a later phase)
- ✅ [Data Packages](docs/admin/data-packages.md) — upload/build/explore/scope/delete mission-package zips
- ✅ [Import](docs/admin/import.md) — drag-and-drop KMZ/KML/CoT/map-source/package/folder importer
- ✅ [Map Sources](docs/admin/map-sources.md) — ATAK customMapSource manager with XML import/export
- ✅ [Offline Maps](docs/admin/offline-maps.md) — MBTiles area downloads, import, publish as data packages
- ✅ [Map Studio](docs/admin/map-studio.md) — build custom vector/MBTiles tile packages for an area (Geofabrik region or bbox) via the Planetiler sidecar; also the 3D-buildings packages
- ✅ [Elevation](docs/admin/elevation.md) — DTED packages from Copernicus GLO-30 for a bounding box
- ✅ [Packages](docs/admin/packages.md) — ATAK update server (APK upload, product.infz, auto-install flags)
- ✅ [Device Profiles](docs/admin/device-profiles.md) — ATAK preference push at enrollment/connection
- ✅ [Users](docs/admin/users.md) — accounts, roles, disable/delete, password reset, per-user connection packages
- ✅ [Access Control](docs/admin/access-control.md) — channels, groups, per-user IN/OUT grants
- ✅ [Dispatch](docs/admin/dispatch.md) — per-device channel control: exclude a single EUD from a channel its owner holds, without touching the account grant
- ✅ [API Keys](docs/admin/api-keys.md) — long-lived `ftk_` keys for scripts and integrations
- ✅ [Network](docs/admin/network.md) — port firewall, allowlists, service ports, per-listener certificates + built-in ACME
- ✅ [Security Map](docs/admin/security-map.md) — user → EUD → certificate accountability with revocation
- ✅ [Certificates](docs/admin/certificates.md) — CA console: issue/revoke/restore client certs, CRL, truststore
- ✅ [Plugins](docs/admin/plugins.md) — install/toggle/remove/download plugin bundles + built-ins
- ✅ [Development](docs/admin/development.md) — plugin SDK reference + live endpoint/job introspection
- ✅ [Logs](docs/admin/logs.md) — live log tail with level/text filters
- ✅ [Docs](docs/admin/docs.md) — in-console reader for the shipped Markdown docs
- ✅ [EUDs](docs/admin/euds.md) — device roster with presence, owners, cert bindings
- ✅ [Meshtastic](docs/admin/meshtastic.md) — mesh channel registry (share-URL decode, PSK generator)
- ✅ [Geofences](docs/admin/geofences.md) — server-side regions with crossing events + TAK alert broadcast
- ✅ [Alerts](docs/admin/alerts.md) — live emergency-beacon board with server-side cancel
- ✅ [CasEvac](docs/admin/casevac.md) — 9-line MEDEVAC list/detail/create/delete
- ✅ [Video Streams](docs/admin/video-streams.md) — RTSP/RTMP/HLS feed registry → ATAK video manager, edit/position/active toggle, browser preview
- ✅ [Video Recordings](docs/admin/video-recordings.md) — browse, play, download, and delete server-side recordings
- ✅ [Schedules](docs/admin/schedules.md) — recurring maintenance jobs with run-now
- ✅ [Settings](docs/admin/settings.md) — hostname, cert lifetime, retention, server-wide map defaults

## Missions / Data Sync
- ✅ Create / list / get missions (backend + admin UI); ATAK-side create (`PUT /Marti/api/missions/{name}`) with the standard mission JSON envelope + `t-x-m-n`/`t-x-m-d` net broadcasts
- ✅ Edit (description/tool; name immutable) + delete missions — admin UI row actions, `PUT`/`DELETE /api/missions/{id}` (also fixes the operator roster's delete, which called a route that didn't exist)
- ✅ Persisted subscriptions (owner/subscriber roles, roster, unsubscribe)
- ✅ Changes journal (CREATE_MISSION / ADD_CONTENT / REMOVE_CONTENT with item details) + `secago` filtering
- ✅ Map-item content association (`PUT/DELETE …/contents` uids) + live mission CoT feed (`GET …/cot`)
- ✅ File/attachment sync: `/Marti/sync/upload|missionupload|content|missionquery|search` + `/Marti/api/sync/search|metadata/{hash}/tool` (wire-exact incl. PascalCase keys), hash-associated mission content with `contentResource` in the change feed
- ✅ "Re-add to map" (roster Missions tab): re-publish a mission's items back onto the operator map (web + ATAK) to show + re-sync them
- ⬜ Invitations, keywords, password, logs, guid-route aliases, `<dest mission>` stream routing

## Federation
- ✅ Create / list federation connections (backend + admin UI)
- ✅ Edit / enable-disable / delete federation connections (`PUT`/`DELETE /api/federations/{id}` + admin UI row actions)
- ⬜ Server-to-server connect, group mapping, CoT routing (gRPC/TLS v1/v2)

## Data Packages
- ✅ File upload (server-side SHA-256 hash/size/mime), content-addressed blob store, download
- ✅ Create / list data package records, RBAC group scope (backend + admin UI)
- ⬜ Manifests + Marti data-package sync API (ATAK mission packages)
- ✅ Delete / edit data packages (`PUT`/`DELETE /api/datapackages/{id}` with orphaned-blob cleanup + admin UI Edit/Delete row actions)
- ⬜ RBAC enforcement (visible only to assigned groups)

## Access Control (RBAC)
- ✅ Groups / roles create + list (backend + admin UI), default seed
- ✅ Edit / delete roles (`PUT`/`DELETE /api/roles/{id}`; built-ins refused, holder-check guards future custom-role assignment — note `NormalizeRole` still coerces user roles to the three built-ins)
- ✅ Searchable "+ Add member…" combobox (type-to-filter over candidate users) on the Access Control admin page
- ✅ Dispatch: admins set any device's per-channel IN/OUT selection, with a recent channel-toggle activity feed
- ⬜ Group-based CoT routing + data-package/mission visibility enforcement
- ⬜ User ↔ group ↔ role assignment

## Plugins
- ✅ Register / list / enable+disable plugins, backend + frontend kind (backend + admin UI)
- ✅ Built-in **ADS-B Aircraft Feed**: `_ADS-B_` channel, local readsb/tar1090 receiver OR free public API (adsb.lol/airplanes.live) OR demo mode — verified live against real adsb.lol traffic
- ✅ Built-in **Watchlist**: uid/callsign/prefix entries, appear + dead-man stale + recovery alerts as `WATCHLIST:` GeoChat broadcasts — full lifecycle verified live
- ✅ Built-in **Notification Bridge**: forwards `b-a-*` emergencies (incl. core geofence `b-a-g` breaches), CasEvac, and prefix-matched chat to ntfy / Telegram / JSON webhook, with per-source cooldown — webhook leg verified live
- ✅ Built-in **Chat Bridge (Telegram)**: All Chat Rooms ↔ Telegram group two-way mirror (long-poll getUpdates; TG senders appear as "Name (TG)"; DMs never mirrored) — needs a bot token to exercise
- ✅ Built-in **Focus Area**: server-wide geographic ingest gate (bbox/circle areas) — positioned track events outside every area are dropped before persist/fan-out, catching AIS/ADS-B feed traffic; `pluginSourcesOnly` default protects own-team PLI; SDK gained `IPluginContext.RegisterCotFilterAsync(IPluginCotFilter)` (filters auto-removed on plugin stop, fail-open on exceptions) — verified live incl. gate-lift on disable
- ✅ Built-in **Intel Summarizer (SITREP)**: every N hours Claude digests chat/alerts/casevac/track volumes into a SITREP posted as a shared note (and optionally to chat); runOnStart for testing — needs an Anthropic key to exercise
- ⬜ Backend plugin loading (assembly) + lifecycle hooks
- ⬜ Frontend plugin surface (dynamic panels/pages)

## Identity, PKI & security
- ✅ Configurable public HTTPS certificate (`FtTak:PublicCert` — certbot-style `CertPemFile`/`KeyPemFile`): the certificate-enrollment endpoint (:8446) presents it (e.g. Let's Encrypt) so a device can enroll with no truststore import; every other TLS surface (:8443 Marti, :8089 CoT) always serves the self-signed FT-TAK CA cert; client certs still minted/verified by the dev CA; restart after renewal (certbot deploy-hook)
- ✅ Port firewall (Admin → Network, `FtTak:Network`): per-port enable/disable + IP/CIDR allowlists for the four TAK listeners (:8087 TCP CoT, :8089 mTLS CoT, :8443 Marti, :8446 enrollment) plus a global allowlist intersected with the per-port ones; applies live to new connections, never gates the web/API HTTP port (no console lockout); persisted to settings.json, audit-logged
- ✅ Dev CA mints server cert; configurable subject (org/OU/locality/state/country/SAN)
- ✅ Users management (create/list/enable/delete, roles) — backend + admin page
- ✅ User passwords (PBKDF2 hash, never serialized)
- ✅ Certificate management: generate/list client certs from the CA, .p12 download, dashboard panel
- ✅ Initial setup wizard (CA settings → admin user+password → done)
- ✅ Web login + bearer-token auth enforcement (login page, token, /api gated, logout)
- ✅ Admin password reset for any user
- ✅ **TAK certificate enrollment** (HTTPS :8446): `/Marti/api/tls/config`, Basic-auth
  `signClient/v2` CSR signing, CA truststore download — ATAK/iTAK auto-enroll
- ⬜ OAuth2/OIDC provider for third-party app SSO + group→role claims (task #19)
- ⬜ ASP.NET Core Identity (refresh tokens, MFA/TOTP, WebAuthn, LDAP)
- ✅ Password verification for ATAK `<auth>` (TCP; enforcement via `Tcp.RequireAuth`)
- ✅ Enrollment/connection data packages (ATAK nested DP + iTAK flat, wire-format-exact; key-free truststore)
- ✅ Certificate revocation + CA-signed CRL + force-disconnect of revoked live sessions
- ⬜ mTLS client-cert → user binding
- ✅ EUD device profiles: `/Marti/api/tls/profile/enrollment` + `/Marti/api/device/profile/connection` (syncSecago/clientUid), admin CRUD `/api/profiles`, preference entries + truststore + install-on-enrollment/-connection APKs bundled
- ✅ ATAK update server: `product.infz`/`repositories.inf`/APK download, admin upload `/api/packages/upload`, update-server prefs baked into ATAK data packages + profiles

## Setup & onboarding
- ✅ First-run setup wizard gates the app until an admin exists; CA config + admin+password
- ✅ `/api/setup/status` + `/api/setup/ca` + `/api/setup/admin`
- ⬜ Server config step (bind addresses, external hostname) + download connection data package

## Media & integrations
- ✅ Video streams: register/edit RTSP/RTMP/HLS/HTTPS feeds → ATAK video manager (`/Marti/vcm`, including ATAK-published feeds and `__video` CoT ingestion), inline browser preview; recordings playback/download/delete ([docs](docs/admin/video-streams.md))
- ✅ Operator map video tool: left-rail feed/recordings panel with HLS player (hls.js), right-docked feed editor, "Place video feed here" context-menu item, camera (`b-i-v`) map markers with Watch/Broadcast/Send-to/Add-to-mission/Edit/Delete menu, roster Video tab; feeds broadcast to all, to a contact, into channels, or into missions
- ✅ Mission restore-to-map: deleting a marker keeps it in its missions; "Removed from map" rows + `/api/missions/{name}/restore` re-ingest the stored or attach-time-snapshotted CoT
- ✅ Video previews render through one shared stream player (hls.js), reused by the admin Video Streams page and the operator feed editor
- ⬜ Embedded media server (MediaMTX) for ingest/restream
- ✅ Meshtastic channel registry: share-URL decode, PSK generator ([docs](docs/admin/meshtastic.md))
- ⬜ Meshtastic live bridge (mesh ↔ CoT traffic)
- ⬜ Mumble VOIP auth

## Platform & ops
- ✅ Clean Architecture (Domain → Application → Infrastructure → Api), net9.0, CQRS
- ✅ EF Core persistence (SQLite default / Postgres)
- ✅ Docker dev/test env (compose: api + Postgres + web/nginx), health checks
- ✅ xUnit tests (domain + protocol)
- ✅ Frontend container + nginx in compose
- ✅ CI pipeline (GitHub Actions: dotnet build+test, frontend build, docker build)
- ✅ **CoT Gateways**: register remote edge gateways (e.g. a Meshtastic bridge) that connect with a dedicated `ftk_` API key, report health over heartbeats, and poll remotely-managed config — admin page + operator roster tab
