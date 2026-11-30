# Network

> Admin console → **Network** — `/admin/network`

Network is the app-level port firewall and listener configuration for the
TAK-facing services: which ports the server listens on, which source IPs may
connect, and which HTTPS certificate each listener serves. Reach for it when
you expose the server to a new network, move a service to a different port, or
switch certificate enrollment from the self-signed CA to a public certificate.

![Network](../screenshots/admin/network.png)

## What you can do

- **Set a global IP whitelist.** Single IPs or CIDR blocks (comma- or
  space-separated); when set, all four TAK ports only accept these sources.
  Per-port lists restrict further on top. The global list is TAK-scoped — it
  does **not** touch the web-console rows, which carry their own allowlists.
- **Firewall the web console and API by IP.** The human-facing console
  (authenticated `/api` + `/hub`) has its own app-level firewall for servers
  with no OS firewall. Allowlist the primary HTTP port (always on — IP-restrict
  only) and the optional direct-HTTPS listener; it denies the browser console
  from any IP off the list while leaving device enrollment, device-facing
  endpoints, and API-key machine clients reachable. A lock-out guard and a CLI
  bypass keep you from fencing yourself out.
- **Enable/disable each TAK port and give it its own allowlist.** The four
  listeners are CoT ingest (plain TCP), CoT stream (mTLS), the secure Marti
  API (mTLS), and certificate enrollment. (CoT — Cursor on Target — is the
  TAK position/event message format; Marti is the TAK server REST API; mTLS
  means clients authenticate with their own certificate.) Saving swaps the
  live policy, so new connections are refused or filtered immediately;
  established streams stay up until the client reconnects. Entries are
  validated server-side and every change is written to the audit log.
- **Change the service ports** — Web HTTP (default 8080), the optional Web
  HTTPS extra listener (443), certificate enrollment (8446), secure Marti API
  (8443), CoT TLS (8089), and CoT TCP (8087). Ports bind at startup, so these
  persist to `settings.json` and raise the restart banner rather than
  rebinding live. Match container port mappings and firewall rules before
  restarting.
- **Choose the HTTPS certificate** served on the enrollment endpoint and the
  optional HTTPS web port, in three modes: the built-in self-signed FT-TAK CA
  cert, an auto-managed Let's Encrypt certificate, or a custom uploaded
  `fullchain.pem` + `privkey.pem` pair (validated before it is accepted). The
  panel shows what the running process actually loaded at boot — subject,
  expiry, and whether a restart is pending.
- **Serve the web UI on an extra HTTPS port** with the public certificate.
  The primary HTTP web port (usually behind a reverse proxy) is unaffected,
  and the extra listener is skipped automatically at startup when a proxy
  already owns the port.
- **Pick a certificate per listener** — the enrollment listener and the HTTPS
  web listener can each use the public certificate or the self-signed CA
  cert. The Marti API and CoT stream always keep the FT-TAK CA that enrolled
  EUDs (End User Devices — ATAK/iTAK clients) trust.

## Web-console firewall

The **TAK Ports** table carries two web rows alongside the four TAK listeners —
the app-level firewall for the human-facing console on servers with no OS
firewall:

- **Web console (HTTP / API)** — the primary HTTP port (usually behind the
  reverse proxy). Always on: you can only IP-restrict it, never switch it off
  (the row shows an **always on** chip instead of an enable toggle). Behind
  nginx it matches the forwarded client IP (`X-Forwarded-For`); a direct
  deployment matches the socket peer.
- **Web console (direct HTTPS)** — the optional extra HTTPS listener (enabled
  in the certificate panel). This one can be disabled as well as IP-restricted,
  and matches the socket peer directly.

Give either row an allowlist (single IPs or CIDR blocks, empty = any). Saving
applies to new requests immediately, the same as the TAK-port rules.

**What it gates and what it leaves alone.** The web firewall guards only the
console's own authenticated traffic — requests under `/api` and `/hub`. It
deliberately never touches:

- TAK certificate enrollment and the device truststore;
- device-facing public endpoints (ATAK descriptors/tiles, basemaps, data
  packages, the gateway one-shot installer, MediaMTX/video hooks);
- API-key machine clients (field gateways, integrations) — a request carrying a
  **valid** `ftk_` key is exempt because it self-authenticates and may arrive
  from an arbitrary IP. A forged or junk `ftk_`-shaped header does not skip the
  gate.

So tightening the web allowlist locks down the browser console without breaking
device connectivity or server-to-server integrations.

**How it composes with the per-TAK-port firewall.** The two systems are
separate. The global whitelist and the four per-port lists (CoT TCP/TLS, Marti,
enrollment) gate the TAK listeners only and never apply to the web rows; the web
rows gate only the console and never apply to the TAK ports. Localhost
(loopback) always passes the web firewall.

### Safety: don't fence yourself out

- **Allowlist your own IP before you save a deny-all.** Add your current address
  (or a covering CIDR) to the web row first, then save.
- **Lock-out guard.** Saving a web-console list that would exclude the IP you're
  editing from is refused with an error naming your current address — add it (or
  a covering CIDR) and try again. The direct-HTTPS row is only guarded when that
  listener is actually serving (web access enabled).
- **Recovery if locked out.** Set `FtTak__Network__WebFirewallBypass=true` on
  the api container (environment / CLI only) and restart. That disables the web
  firewall entirely so you can log back in and fix the list; unset it once the
  rules are corrected. Loopback access from the host always works regardless.

## Let's Encrypt (built-in ACME client)

Enter a public DNS name and contact email, accept the Let's Encrypt Terms of
Service, and enable. The server runs its own ACME client: it answers HTTP-01
challenges on `/.well-known/acme-challenge/{token}` (so port 80 must reach
this server), issues in the background, and re-issues when the certificate is
within 30 days of expiry. The panel reports progress, the last attempt, the
last error, and the current certificate's expiry; **Issue / renew now**
triggers a run immediately. Unlike the other certificate changes, a successful
issue restarts the server by itself a few seconds later (a clean exit the
container's restart policy turns into a reload), so the new certificate is
served without a manual restart.

## Live vs restart

Two kinds of change live on this page:

- **Firewall rules** (TAK Ports table + global whitelist) apply to new
  connections the moment you save.
- **Service ports and certificates** are baked in at startup; saving persists
  them to `settings.json` and flags a pending restart (ACME issuance is the
  one exception — it restarts the server itself).

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/network` | Firewall snapshot: global allowlist, the four TAK-port policies plus the two web-console rows, configured service ports, per-listener cert sources. |
| PUT | `/api/network` | Update the global allowlist and per-port `{ enabled, allowList }` (`cotTcp`, `cotTls`, `marti`, `enrollment`, plus the web rows `webHttp`, `webHttps`); applies immediately. Refuses a web list that would lock out the caller's IP. |
| PUT | `/api/network/ports` | Change service ports (`httpPort`, `webHttpsPort`, `enrollPort`, `secureApiPort`, `tlsPort`, `tcpPort`) and per-listener cert sources (`enrollmentCertSource`, `webCertSource`: `"public"` or `"selfsigned"`); restart to apply. |
| GET | `/api/network/publiccert` | Certificate status: configured vs actually loaded at boot, ACME state, web-access toggle. |
| POST | `/api/network/publiccert` | Upload a custom pair (multipart `cert` + `key`, PEM); switches mode to `custom`. |
| DELETE | `/api/network/publiccert` | Back to self-signed mode; enrollment serves the FT-TAK CA cert after restart. |
| POST | `/api/network/publiccert/acme` | Enable or update Let's Encrypt — `{ domain, email, termsAccepted }`; kicks issuance. |
| POST | `/api/network/publiccert/acme/renew` | Trigger an ACME issue/renew run now. |
| PUT | `/api/network/publiccert/webaccess` | Toggle the extra HTTPS web listener — `{ enabled, port? }`. |

All `/api/network` endpoints require the `administrator` role (bearer token or
`ftk_` API key); non-admins get 403. The one exception is
`GET /.well-known/acme-challenge/{token}`, which is unauthenticated by design
so the Let's Encrypt CA can validate the domain over plain HTTP.

## Related

- [Certificates](./certificates.md) — the FT-TAK CA and client certificates that the mTLS ports verify against.
- [Security Map](./security-map.md) — see where connections are actually coming from before you tighten allowlists.
- [Settings](./settings.md) — the rest of the server configuration, persisted the same way via `settings.json`.
- [EUDs](./euds.md) — the devices connecting through these ports.
