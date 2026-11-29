# Admin Console

The FT-TAK admin console lives at `/admin` in the web client and is available
to accounts with the `administrator` role — anyone else is routed back to the
operator map. The left-hand nav lists every console page (the search box at the
top filters it), and the **Map** item returns to the operator view.

Every menu item is documented below, in nav order. Each guide carries a
screenshot, the workflows the page supports, and the REST API behind it.

![Dashboard](../screenshots/admin/dashboard.png)

| Page | What it's for |
| --- | --- |
| [Dashboard](./dashboard.md) | Live server overview: counters, process telemetry, fleet/EUD table, health, and one-click TAK client onboarding. |
| [Missions](./missions.md) | Registry for TAK Data Sync missions: create, retag, describe, and delete the feeds EUDs subscribe to. |
| [Federations](./federations.md) | Manage server-to-server federation links (name, host:port, protocol v1/v2, enabled) for CoT exchange with other TAK servers. |
| [Data Packages](./data-packages.md) | Upload, build, explore, scope, and delete the ATAK mission-package zips the server offers to devices. |
| [Import](./import.md) | Universal importer: upload KMZ/KML, CoT, map sources, data packages or folders, then route each item where it belongs. |
| [Map Sources](./map-sources.md) | Manage ATAK-compatible tile sources: add, import/export customMapSource XML, and feed them to EUDs or data packages. |
| [Map Studio](./map-studio.md) | Built-in tile studio: build custom vector map packages (Planetiler sidecar) that drive the web map's 3D Buildings, or stage an ATAK basemap. |
| [Offline Maps](./offline-maps.md) | Bulk-download map areas to MBTiles for disconnected ops — sideload, publish as data packages, or serve the web map. |
| [Elevation](./elevation.md) | Build RBAC-scoped DTED elevation data packages from the Copernicus GLO-30 DEM for any bounding box. |
| [Packages](./packages.md) | Built-in ATAK update server: upload plugin/app APKs, auto-install on enrollment/connection, served via product.infz. |
| [Device Profiles](./device-profiles.md) | Push ATAK preference entries to devices at enrollment or on connect, scoped by group, device UID, or fleet-wide. |
| [Users](./users.md) | Create, role-assign, disable, and delete console accounts, and download per-user ATAK/iTAK connection packages. |
| [Access Control](./access-control.md) | Channels, groups, and per-user IN/OUT grants that decide which CoT traffic reaches which users. |
| [Dispatch](./dispatch.md) | Per-device channel control: exclude a single EUD from a channel its owner holds, and watch devices re-select channels live. |
| [API Keys](./api-keys.md) | Mint, disable, and delete long-lived `ftk_` API keys for scripts and integrations; plaintext shown once. |
| [Network](./network.md) | Port firewall, IP allowlists, service ports, and HTTPS certificates (self-signed, Let's Encrypt, or custom) per listener. |
| [Security Map](./security-map.md) | User → EUD → certificate accountability view with cross-linked pivots, unowned-credential audit and in-place revocation. |
| [Certificates](./certificates.md) | CA console: issue .p12 client certificates for TAK devices, browse the issued ledger, and revoke or restore them. |
| [Plugins](./plugins.md) | Install, toggle, remove and download server-side plugins — built-in defaults plus uploaded .zip bundles. |
| [Development](./development.md) | Plugin SDK reference with live introspection: version, capability catalogue, snippets, and registered endpoints/jobs. |
| [Logs](./logs.md) | Live browser tail of the server log — cursor-polled ring buffer with level/text filters, pause and auto-scroll. |
| [Docs](./docs.md) | In-console reader for the project's shipped Markdown docs, served from the running build itself. |
| [EUDs](./euds.md) | Live roster of connected TAK devices with presence, owner accounts, certificate bindings, and roster delete. |
| [Meshtastic](./meshtastic.md) | Registry of Meshtastic LoRa mesh channels — decode share URLs into stored channels and mint PSKs. |
| [Gateways](../cot-gateway.md) | Remotely-managed CoT gateways (first type: Meshtastic) that register, heartbeat, and pull config from the server — health and status live. |
| [Geofences](./geofences.md) | Server-side monitored regions that log crossings and broadcast TAK emergencies — evaluation ATAK alone can't do. |
| [Alerts](./alerts.md) | Live emergency-beacon board: watch active b-a-* alerts with callsign/type/location and cancel them server-side. |
| [CasEvac](./casevac.md) | 9-line MEDEVAC requests: list and inspect reports, raise a CasEvac that opens natively in ATAK, delete with fan-out. |
| [Video Streams](./video-streams.md) | Register RTSP/RTMP/HLS/HTTPS feeds that auto-populate ATAK's video manager, with inline browser preview. |
| [MediaMTX Manager](./mediamtx.md) | The FT-TAK-authed video gateway: publish RTSP/RTMP in, watch in-browser (HLS) or on a CCTV video wall, auto-publish to clients, record. |
| [Video Recordings](./video-recordings.md) | Browse and play back video files saved to the server's recordings directory, straight from the browser. |
| [Schedules](./schedules.md) | Plan the server's recurring maintenance jobs — purge sweeps and cert renewal — with run-now and per-job intervals. |
| [Settings](./settings.md) | General server configuration: public hostname, cert lifetime, enrollment HTTPS cert, CoT retention, and map defaults. |

Two nav entries are not pages of their own: **Map** returns to the operator
view, and **API Docs** opens the interactive Swagger UI the server hosts at
`/api/docs`.

Unless a guide says otherwise, the REST endpoints behind these pages require
an administrator bearer token (web login) or an `ftk_` API key — see
[API Keys](./api-keys.md).
