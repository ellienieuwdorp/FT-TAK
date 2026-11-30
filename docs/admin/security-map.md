# Security Map

> Admin console → **Security Map** — `/admin/security-map`

This page answers one question: does every credential on the server trace back
to a person? It joins the three security entities — user accounts, EUDs (End
User Devices — the phones/tablets running ATAK or iTAK) and issued client
certificates — into one accountability view, navigable from any side. Reach
for it during a security review, or whenever you need to know what a given
user, device or certificate is connected to.

![Security Map](../screenshots/admin/security-map.png)

## What you can do

- **Pivot three ways.** *By User* shows each account with its enrolled EUDs
  and any certificates issued to it that were never used by a device; *By EUD*
  is one row per device (callsign, UID, platform, status, owner, certificate,
  last seen); *By Certificate* is one row per issued certificate (serial,
  issued/expiry/revoked dates, status, user, EUD binding).
- **Follow cross-links.** Every username, EUD UID and certificate serial is a
  link: clicking it switches to that entity's pivot, scrolls to it and briefly
  highlights it. Other pages deep-link in the same way via the URL hash
  (`#user=…`, `#eud=…`, `#cert=…`).
- **Filter from the summary tiles.** The six tiles at the top (Users, EUDs,
  Certificates, Unowned EUDs, Unbound Certs, Revoked Live) double as filters —
  e.g. *Unbound Certs* shows certificates never used by a device, *Revoked
  Live* shows certificates revoked but not yet expired.
- **See source IPs.** EUD tables (here and on the EUDs page) carry an IP
  column with each device's last connection source, and every user panel shows
  the account's current login IP (last login IP on hover). The audit feed's
  login, enrollment, connect and channel-toggle entries also record the source
  `ip` and acting `client`.
- **Audit the unowned.** The *By User* pivot ends with an "Unowned" panel
  listing every EUD and certificate with no owning account — things that can
  reach the server without tracing back to a person. Rows without an owner are
  also tinted in the EUD and certificate tables.
- **Revoke and restore certificates** in place. Revoking drops any live
  connection presenting that certificate (the page reports how many),
  blocks reconnection at the next TLS handshake and rebuilds the CRL
  (certificate revocation list). Restore undoes it.
- **Mass-revoke or mass-restore** from the *By Certificate* pivot, mirroring
  the Certificates page. Each row carries a checkbox (with a select-all box in
  the header); ticking one or more reveals a bar — "N selected", *Revoke
  selected*, *Restore selected*, *Clear*. The whole batch rebuilds the CRL
  once, not per certificate, and the revoke reports the total live connections
  dropped. Unknown or already-in-state serials are skipped, so a partial
  selection still succeeds.
- **Delete certificate records** — but only once a certificate is revoked or
  expired. The server refuses (409) to delete an active certificate's ledger
  row, since the certificate would still pass the mTLS handshake with no trace
  in the registry.
- **Delete EUDs** from the roster. Deleting an EUD does not revoke its
  certificate — revoke that too if the device must not reconnect.

## API

| Method | Path | Description |
| ------ | ---- | ----------- |
| GET | `/api/users` | List accounts (OTS-paginated shape). |
| GET | `/api/eud` | List EUDs with owner username and connection status (OTS-paginated; the page requests `per_page=200`). |
| GET | `/api/certs` | CA info plus the issued-certificate ledger: `{ ca, issued }`. |
| POST | `/api/certs/{serial}/revoke` | Revoke: mark the record, rebuild the CRL, drop live connections; returns `{ revoked, serialNumber, commonName, connectionsDropped }`. |
| POST | `/api/certs/{serial}/unrevoke` | Restore a revoked certificate and rebuild the CRL. |
| POST | `/api/certs/revoke` | Mass-revoke the selected serials (body `{ serials }`); one CRL rebuild for the whole batch; returns `{ revoked, connectionsDropped }`. |
| POST | `/api/certs/unrevoke` | Mass-restore the selected serials (body `{ serials }`); one CRL rebuild; returns `{ unrevoked }`. |
| DELETE | `/api/certs/{serial}` | Delete a ledger record; 409 `{ error }` while the certificate is still active (neither revoked nor expired). |
| DELETE | `/api/eud?uid=…` | Remove an EUD from the roster; returns `{ deleted }`. |

All certificate writes require the `administrator` role, and `GET /api/users`
is administrator-only (non-admins get a 403). `GET /api/eud` and
`GET /api/certs` accept any authenticated bearer token. `DELETE /api/eud`
accepts a native bearer token of any role; callers using OTS-style token
transports must be administrators.

## Related

- [Certificates](./certificates.md) — the CA, issuing certificates, truststore and CRL.
- [EUDs](./euds.md) — the device roster this page joins against.
- [Users](./users.md) — accounts, roles and enrollment packages.
- [Access control](./access-control.md) — what an authenticated identity may send and receive.
