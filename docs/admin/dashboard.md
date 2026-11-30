# Dashboard

> Admin console → **Dashboard** — `/admin`

The Dashboard is the landing page of the admin console: a live situational
overview of the server. It answers "is the server healthy, who is connected,
and how do I get a new device talking to it" in one screen, refreshing itself
every 5 seconds.

![Dashboard](../screenshots/admin/dashboard.png)

## What you can do

- **Watch the headline counters** — nine stat tiles: EUDs online (an EUD —
  *End User Device* — is a connected TAK client such as ATAK, iTAK or WinTAK),
  CoT events stored (CoT — *Cursor on Target* — is the TAK message format),
  missions, federations, data packages, groups, users, issued certificates and
  registered plugins. All counts come from `GET /api/stats`.
- **Monitor server performance** — CPU load (meter turns amber at 60 %, red at
  85 %), memory (working set, managed, GC heap), data-volume storage (used /
  total on the drive hosting the data directory, with a meter that turns amber
  at 75 %, red at 90 %, plus the free space remaining), thread count, GC
  collections per generation, uptime since process start, and the .NET runtime /
  OS string, from `GET /api/stats/system`. CPU is an instantaneous rate since
  the previous poll, not a lifetime average; the storage figures track actual
  disk consumption (`df`-style used / total), not just the server's own files.
- **See fleet composition** — devices grouped by platform and by app version,
  derived from the `takv` detail each client reports in its self-position CoT.
- **Browse the EUD table** — every device seen inside the presence window
  (default 300 s): callsign, platform, UID, app version, team, last seen, and
  the **mapped certificate** — the newest non-revoked issued cert whose common
  name matches the device callsign, with serial, expiry and a `revoked` badge.
- **Check server health** — status chip, CoT TCP port and database provider
  from `GET /api/health`, alongside the fixed realtime hub path (`/hub/cot`).
- **Restart the server** (`POST /api/system/restart`, audited as
  `system.restart`). The server answers, exits cleanly, and the container's
  `restart: unless-stopped` policy brings it straight back; the page polls
  `/api/health` and reloads when it answers again. Under a bare `dotnet run`
  there is no supervisor to do that, so the confirm dialog warns that this
  would simply stop the server.
- **Connect a TAK client** — the "TAK Client Connection" panel shows the host
  and the four listener ports (streaming TLS, cert enrollment, secure API,
  plaintext CoT) and offers one-click downloads: a ready-to-import connection
  package for ATAK/WinTAK or iTAK, or the CA truststore alone (`.p12`).
- **Issue a client certificate** — the embedded Certificate Authority panel
  shows the CA subject/validity and issued-cert count, and issues a new client
  certificate by common name (the `.p12` downloads immediately). The full
  issued-certificate table with revoke/restore lives on the
  [Certificates](./certificates.md) page.

## Connection packages

The quickest way to onboard a device is the connection package: a `.zip`
bundling the CA truststore, a freshly issued client certificate and a TLS
connection profile for this host and streaming port. The client imports it and
connects over mTLS (mutual TLS — both sides present certificates) with no
on-device enrollment round-trip.

ATAK/WinTAK and iTAK need genuinely different package layouts, so pick the
matching button. The issued certificate's common name defaults to the
signed-in user (override with `?cn=`), and the record is bound to the account
that downloaded it. Both the truststore and the client `.p12` use the
well-known TAK password `atakatak`.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | /api/stats | Dashboard counters: EUDs online, CoT stored, missions, federations, data packages, groups, users, certificates, plugins |
| GET | /api/stats/system | Process telemetry: CPU %, memory, data-volume storage (used/total/free), threads, GC, uptime, runtime/OS |
| GET | /api/stats/devices | Fleet breakdown by platform and version, plus the per-device list |
| GET | /api/health | Server status, database provider and listener ports |
| GET | /api/certs | CA subject/validity and the issued-certificate list |
| POST | /api/certs | Issue a client certificate (`{ commonName }`) — returns PEM and base64 `.p12` |
| GET | /api/certs/truststore | Download the CA truststore (`.p12`, password `atakatak`) |
| GET | /api/enrollment/package | Connection package zip — `?client=atak\|itak`, optional `name`, `host`, `cn` |

`GET /api/health` is public. Every other endpoint requires a valid bearer
token or an `ftk_`-prefixed API key; `POST /api/certs` additionally requires
the `administrator` role (the auth middleware treats unsafe methods on
`/api/certs` as admin-only writes).

## Related

- [Certificates](./certificates.md) — full issued-cert table, revoke/restore, CRL
- [EUDs](./euds.md) — the device roster in detail
- [Network](./network.md) — the listener ports shown in the connection panel
- [Users](./users.md) — the accounts behind the user counter
