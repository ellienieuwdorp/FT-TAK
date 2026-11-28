# Users

> Admin console → **Users** — `/admin/users`

Manages the accounts that sign in to the FT-TAK web console and API: create
them, assign a role, reset passwords, disable or delete them, and hand each
user a ready-to-import connection package for their TAK client (ATAK/WinTAK on
Android/Windows, iTAK on iOS).

![Users](../screenshots/admin/users.png)

## What you can do

- **List accounts** — username, email, role, active/disabled status, and last
  login time. The role chip shows `administrator` if the account holds that
  role, otherwise its first role.
- **Create an account** — username (required), optional display name and
  password, and a role: `administrator`, `operator`, or `viewer` (anything
  else is stored as `operator`). New accounts are created enabled.
- **Download a connection package** — the **ATAK pkg** / **iTAK pkg** buttons
  fetch a data package for that user (see below).
- **Reset a password** — prompts for a new password and sets it. The backend
  requires at least 8 characters, rejects `@` and `:`, and revokes every
  outstanding token for that user, so they must sign in again.
- **Disable / enable an account** — disabling doesn't delete the user's
  tokens, but new sign-ins are refused, API keys stop resolving, and the
  OTS-compat auth gate re-checks the account's active flag on every request,
  so a disabled user is locked out of those routes immediately; re-enabling
  makes the same tokens work again. (The native `/api` routes check only token
  expiry, so an existing session keeps working there until its token runs
  out.)
- **Delete an account** — removes the user, their channel memberships, and
  their tokens. The server refuses to delete the account you are signed in as.

## Connection packages

A connection package is a TAK *data package* (a zip) that a TAK client imports
to configure its server connection in one step — no on-device certificate
enrollment round-trip. The **ATAK pkg** / **iTAK pkg** buttons call
`GET /api/enrollment/package` with `cn=<username>`, which:

- issues a fresh client certificate from the server CA with the user's
  username as the common name (it appears afterwards under
  [Certificates](./certificates.md)),
- bundles it with the CA truststore (both PKCS#12, password `atakatak` — the
  TAK convention) and a connection profile pointing at the server's TLS CoT
  port (CoT, *Cursor on Target*, is the TAK event protocol),
- packages everything in the format the client expects: a nested
  MANIFEST-based package for ATAK/WinTAK, a flat zip for iTAK.

The profile host is the `host` query parameter if given, else the configured
base hostname, else the hostname the browser used to reach the server.

## API

| Method | Path | Description |
| ------ | ---- | ----------- |
| GET | `/api/users` | List accounts (OTS-paginated shape; supports `page`, `per_page`, `username`/`email` filters, `sort_by`, `sort_direction`). |
| POST | `/api/users` | Create an account: `{ username, displayName, role, enabled, password }`. |
| POST | `/api/user/activate` | Enable a disabled account: `{ username }`. |
| POST | `/api/user/deactivate` | Disable an account: `{ username }`. |
| POST | `/api/user/password/reset` | Set a new password and revoke the user's tokens: `{ username, new_password }`. |
| POST | `/api/user/delete` | Delete an account (not your own): `{ username }`. |
| GET | `/api/enrollment/package` | Download an ATAK/iTAK connection package: `?client=atak\|itak&name=&host=&cn=`. |

All `/api/users` and `/api/user/*` routes require the `administrator` role
(non-admins get a 403); `/api/enrollment/package` accepts any valid bearer
token or API key, and session-token calls bind the issued certificate to the
caller's account (API-key calls leave it unbound).

## Related

- [Access control](./access-control.md) — roles and channel membership.
- [Certificates](./certificates.md) — the CA and the client certificates these packages issue.
- [API keys](./api-keys.md) — non-interactive credentials tied to a user.
- [EUDs](./euds.md) — the End User Devices (TAK clients) that connect with these packages.
