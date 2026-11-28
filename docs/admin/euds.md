# EUDs

> Admin console → **EUDs** — `/admin/devices`

A live roster of the End User Devices (EUDs — the TAK client devices such as
ATAK on Android, WinTAK, or iTAK) connected to the server. Reach for it to see
who is online right now, which account owns each device, and which client
certificate it is bound to — or to remove a device from the roster.

![EUDs](../screenshots/admin/euds.png)

## What you can do

- **Watch live presence** — the table polls the server every 5 seconds and
  lists devices seen in the last 5 minutes. Each row shows callsign, UID,
  device and OS, TAK version, platform, team and team role, an
  **ONLINE/OFFLINE** chip (a device goes stale 5 minutes after its last CoT —
  *Cursor on Target*, the TAK event protocol — report), last-seen age, and the
  last reported position.
- **See who owns a device** — the **Owner** column shows the account the
  device is bound to (the phone number appears as a tooltip) and links to the
  [Security Map](./security-map.md) filtered to that user.
- **See the device's certificate** — the **Certificate** column shows the
  client certificate bound to the device. When re-enrolment has left several
  certificates behind, the best one wins (non-revoked first, then latest
  expiry). The chip links into the Security Map by certificate serial, or by
  EUD UID when no certificate is bound.
- **Refresh** — presence polls automatically; ownership and certificate
  bindings load once when the page opens, and the **Refresh** button reloads
  all three.
- **Delete a device** — removes it from the roster after a confirmation
  prompt. Deleting alone does not block reconnection: revoke the device's
  certificate too (see [Certificates](./certificates.md)) to keep it out.

## How the table is assembled

Each row merges three sources by the device UID:

1. `GET /api/euds` — the native presence feed (polled every 5 s): status,
   last seen, last position, device/OS/version.
2. `GET /api/eud` — the OTS-compatible roster: the owning username and phone
   number. Fetched once on mount and on **Refresh**.
3. `GET /api/certs` — the issued-certificate ledger; certificates carry an
   `eudUid` binding recorded when the device first connects over TLS with that
   certificate. Fetched once on mount and on **Refresh**.

## API

| Method | Path | Description |
| ------ | ---- | ----------- |
| GET | `/api/euds` | Live presence: EUDs seen in the last 5 minutes (callsign, uid, device, os, takVersion, platform, teamName, teamRole, lastSeen, lastPoint). `?includeStale=true` widens the window to 24 h. |
| GET | `/api/eud` | OTS-compatible paginated roster (snake_case rows with `username` and `phone_number`); the page requests `?per_page=200`. Supports `page`, `per_page`, `callsign`/`uid`/`username` filters, `sort_by`, `sort_direction`. |
| GET | `/api/certs` | CA info plus the issued-certificate ledger; rows carry `eudUid` when bound to a device. |
| DELETE | `/api/eud?uid=<uid>` | Remove the EUD from the roster; returns `{ deleted }`. |

All endpoints require a valid bearer token or API key, and none of the reads
are admin-only — any authenticated user sees the full roster. `DELETE
/api/eud` passes with any native bearer token; callers authenticating
OTS-style (`Authentication-Token` header or `auth_token` query parameter) or
with an API key must hold the `administrator` role.

## Related

- [Security Map](./security-map.md) — the user ↔ certificate ↔ EUD graph the Owner and Certificate links open.
- [Certificates](./certificates.md) — revoke a device's certificate to block reconnection.
- [Users](./users.md) — the accounts that own devices, and their connection packages.
- [Device profiles](./device-profiles.md) — configuration delivered to EUDs at enrolment and on connect.
