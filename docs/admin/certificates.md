# Certificates

> Admin console → **Certificates** — `/admin/security`

TAK clients (ATAK, iTAK, WinTAK — the apps on EUDs, End User Devices)
authenticate to the server's TLS CoT listener with a client certificate (mTLS).
This page is the server's certificate authority (CA) console: check the CA,
mint a client certificate for a device, and revoke it again when the device is
lost or decommissioned.

![Certificates](../screenshots/admin/certificates.png)

## What you can do

- **See the CA at a glance** — subject, expiry date, and how many client
  certificates it has issued. The same panel appears in compact form on the
  dashboard; this page adds the full ledger table.
- **Generate a client certificate** from a common name (CN, e.g.
  `ATAK-RAVEN01`). The server creates an RSA-2048 key, signs it with the CA
  for client authentication, records it in the ledger, and the browser
  downloads `<CN>.p12` (a PKCS#12 bundle of certificate + private key)
  immediately. The `.p12` is exported without a password. Validity comes from
  the `CertValidityDays` option (default 730 days, clamped to 1–7300).
- **Browse the issued-certificate ledger** — common name, serial number,
  issued and expiry dates, and a valid/revoked status chip.
- **Revoke a certificate.** After a confirmation prompt the server marks it
  revoked, refreshes the in-memory revoked set so the next TLS handshake
  rejects it, rebuilds the signed CRL (Certificate Revocation List), and
  force-closes any live connection presenting that serial — the page reports
  how many connections were dropped.
- **Restore a revoked certificate** — clears the revoked flag and rebuilds the
  CRL, so the device can reconnect without re-enrolling.
- **Revoke or restore many certificates at once** — tick the per-row
  checkboxes (or the header box to select all), then use the **Revoke
  selected** / **Restore selected** action bar that appears above the ledger.

## How a revoke takes effect

Revocation is enforced three ways at once, so there is no window where a
revoked device stays usable:

1. the serial joins the in-memory revoked set — the next mTLS handshake is
   rejected;
2. the CA re-signs its CRL (served as PEM at `GET /api/certs/crl`) for
   clients and peers that check it;
3. any live session already authenticated with that certificate is
   disconnected immediately.

**Restore** reverses all of it. Ledger rows for certificates that are revoked
or expired can also be deleted through the API (`DELETE /api/certs/{serial}`);
the server refuses to delete a still-active certificate, because that would
leave a credential that passes the handshake with no trace in the registry.

## Mass revoke and restore

The ledger has a checkbox column. Tick individual rows, or use the header
checkbox to select the whole table (it shows an indeterminate state for a
partial selection). Once anything is selected, an action bar appears above the
table with the selected count and three buttons:

- **Revoke selected** asks for confirmation, then revokes every ticked
  certificate in a single request. The CRL rebuild and revoked-set refresh run
  **once for the whole batch** (not per certificate), and dropped live
  connections are summed — the page reports how many certificates were revoked
  and how many connections were dropped.
- **Restore selected** clears the revoked flag on the ticked certificates and
  rebuilds the CRL. There is no confirmation prompt.
- **Clear** drops the selection without acting.

Serials that are unknown or already in the target state are skipped silently,
so a mixed selection still succeeds. The mass-action controls appear only on
the full Certificates page, not the compact dashboard panel.

## Getting the certificate onto a device

The `.p12` from this page is the device's identity; the device must also trust
the server, by importing the CA truststore
(`GET /api/certs/truststore`, a PKCS#12 with password `atakatak`). The
**Users** page and the dashboard can bundle both into a ready-to-import
ATAK/iTAK connection data package. Devices can instead enroll themselves over
the certificate-enrollment port — those certificates are signed by this same
CA. Note that the certificate CN is also the identity used for channel routing
on the Access Control page.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/certs` | CA info (`{ subject, notBefore, notAfter }`) plus the issued-certificate ledger. |
| POST | `/api/certs` | Issue a client certificate (`{ "commonName", "username"? }`); returns the serial, PEM and `pfxBase64`. |
| POST | `/api/certs/{serial}/revoke` | Revoke by serial: rebuild the CRL and drop live sessions; returns `connectionsDropped`. |
| POST | `/api/certs/{serial}/unrevoke` | Restore a revoked certificate and rebuild the CRL. |
| POST | `/api/certs/revoke` | Mass-revoke by serial list (`{ "serials": [...] }`); one CRL rebuild and connection sweep for the whole batch; returns `{ revoked, connectionsDropped }`. |
| POST | `/api/certs/unrevoke` | Mass-restore by serial list (`{ "serials": [...] }`); rebuilds the CRL; returns `{ unrevoked }`. |
| DELETE | `/api/certs/{serial}` | Delete a ledger row; 409 while the certificate is still active (revoke it first). |
| GET | `/api/certs/crl` | The signed X.509 CRL as PEM (empty until a revoke has built one). |
| GET | `/api/certs/truststore` | Download the CA truststore (`fttak-truststore.p12`, password `atakatak`). |

All endpoints require a valid bearer token or API key; the `GET`s are open to
any authenticated caller, while every write (`POST` or `DELETE`) under
`/api/certs` additionally requires the `administrator` role (enforced centrally
in the auth middleware).

## Related

- [Users](./users.md) — accounts, and the ready-to-import enrollment data package download.
- [EUDs](./euds.md) — the devices that connect with these certificates.
- [Access Control](./access-control.md) — the certificate CN is the identity channel grants key on.
- [Network](./network.md) — the TLS listeners these client certificates authenticate against.
