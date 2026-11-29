# Settings

> Admin console → **Settings** — `/admin/settings`

Settings is the server's general configuration page: the public hostname baked
into generated artifacts, client-certificate lifetime, the HTTPS certificate on
the enrollment port, CoT history retention, and the server-wide defaults for
the operator map. Reach for it after install (set the hostname before handing
out enrollment packages) or when the database needs taming.

![Settings](../screenshots/admin/settings.png)

## What you can do

- **Set the base hostname.** The host clients use to reach the server; it is
  baked into generated TAK data packages (the `connectString`, e.g.
  `tak.example.com:8089:ssl`) and other server-generated links. Leave blank to
  use whatever host each request arrived on. The server strips any scheme,
  port, or path you paste, keeping just the host. Applies immediately.
- **Set the client-certificate validity** in days (1–7300, default 730). This
  is the lifetime of certificates the FT-TAK CA issues — enrollment packages,
  CSR signing, manual issue. Applies to newly issued certificates only.
- **Choose the enrollment HTTPS certificate.** The certificate served on the
  enrollment port (default 8446) where EUDs (End User Devices — ATAK/iTAK
  clients) fetch their client certificate. *Self-signed* uses the FT-TAK CA
  cert; *Let's Encrypt / custom PEM* points at a `fullchain.pem` +
  `privkey.pem` pair on the server's filesystem, so a phone can enroll without
  importing a truststore first. The panel shows what the running process
  actually loaded (subject, expiry); changing it requires a restart because
  Kestrel binds the certificate at startup. Every other TLS surface (Marti
  API, CoT stream) always keeps the FT-TAK CA cert.
- **Configure CoT journal retention.** CoT (Cursor on Target) events are the
  server's history — positions, track trails, chat, markers — so this bounds
  the database. Toggle the automatic sweep, set the max age in days (1–3650),
  the sweep interval in minutes (5–1440), and an optional cap of N newest
  events per object UID (0 = unlimited). "Always keep each object's latest
  event" preserves the most recent event per UID so static markers survive
  trimming. The panel shows when the last sweep ran and how many rows it
  deleted; **Clean up now** runs a sweep immediately.
- **Set operator map defaults** — default basemap, default view mode (2D / 3D
  terrain / 3D+, see below), shape fill opacity, object and label size,
  track-label zoom, render distance, callsign labels, standby devices. These
  are server-wide defaults for the map's gear panel: every browser uses them
  for any setting its user has not changed locally, and a local change always
  wins on that browser. Applies on the next page load; no restart.
- **See the configured ports** (read-only): web HTTP, CoT TLS stream,
  plaintext CoT, certificate enrollment, and the secure Marti API. Edit them
  on the [Network](./network.md) page.

## Operator map view modes (2D / 3D / 3D+)

The operator map has three view modes, cycled by the button under the zoom
controls (the label always shows the *next* mode in the cycle) or toggled from
the Layers panel's Terrain group:

- **2D** — the flat map. Nothing 3D is downloaded or rendered.
- **3D** — real terrain: the base map drapes over elevation tiles and the
  camera tilts. Aircraft and vessel tracks (ADS-B, AIS, any air/sea CoT)
  render as 3D models at their reported altitude and heading — aircraft fly at
  their true height above the terrain; vessels sit on the surface. Zoomed out
  past the map's level-of-detail threshold, tracks fall back to the usual GPU
  dots; very large fleets keep the nearest ~2000 as models and the rest as
  dots. Labels, click selection and box/lasso select keep working on modeled
  tracks.
- **3D+** — everything 3D: EUD team members and operator-placed markers render
  as 3D models too. CasEvac and emergency-alert pins always keep their
  unmistakable flat markers.

The chosen mode persists per browser with the camera view. **Default view
mode** in the map defaults (above) sets what a browser that has never used the
map starts in. The 3D model renderer is fetched on first use, so operators who
stay in 2D never download it; terrain tiles come through the same caching
proxy as the base maps (see [Offline Maps](./offline-maps.md) to pre-seed the
`terrarium` elevation source for disconnected use).

## How changes persist

`PUT /api/settings` is a partial update — only the fields you send change.
Changes mutate the live options in memory (hostname, cert validity, and
retention take effect immediately) and persist to `{DataDir}/settings.json`,
which is re-applied on the next boot. The enrollment certificate is the one
exception: persisted the same way, but only picked up at startup. Map defaults
live separately in `{DataDir}/map-defaults.json` as a flat key→value object
(max 100 keys, scalar values only); the keys are opaque to the server — the
frontend owns the set — and saves are recorded in the audit log.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/settings` | Current settings plus read-only context: ports, active enrollment certificate (subject/expiry), last retention sweep time and rows deleted. Any authenticated user. |
| PUT | `/api/settings` | Partial update: `baseHostname`, `certValidityDays`, `retention*` fields, `enrollmentCertType` (`selfsigned` clears the PEM paths) with `enrollmentCertFile`/`enrollmentKeyFile`. Numeric fields are clamped server-side. Admin only. |
| POST | `/api/settings/retention/sweep` | Run a retention sweep now; returns `{ deleted }`. Admin only. |
| GET | `/api/map-defaults` | Server-wide operator-map defaults as a flat JSON object; `{}` when none saved. Any authenticated user. |
| PUT | `/api/map-defaults` | Replace the map defaults with a flat JSON object (max 100 keys; string/number/boolean/null values). Admin only (403 otherwise). |

All endpoints require authentication (bearer token or `ftk_` API key); reads
are open to any authenticated user, while writes require the `administrator`
role — `PUT`/`POST` under `/api/settings` via the auth middleware's
admin-write gate, `PUT /api/map-defaults` via an in-handler role check.

## Related

- [Network](./network.md) — edit the service ports shown here, per-listener certificates, and the built-in Let's Encrypt client.
- [Certificates](./certificates.md) — the FT-TAK CA issuing client certificates with the validity set here.
- [EUDs](./euds.md) — the devices whose CoT history the retention sweep trims.
- [Plugins](../PLUGINS.md) — feed plugins (AIS, ADS-B) have their own "persist to history" toggle, often a better lever than per-track caps.
