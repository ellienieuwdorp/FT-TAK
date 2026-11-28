# API Keys

> Admin console → **API Keys** — `/admin/apikeys`

This page manages **API keys** — long-lived `ftk_…` credentials for scripts and
integrations that can't do an interactive login. Reach for it when a monitoring
job, CI pipeline, or external tool needs to call the FT-TAK REST API on its own.

![API Keys](../screenshots/admin/api-keys.png)

## What you can do

- **Create a key** with a required name, an optional owning user (defaults to
  you; minting for someone else is administrator-only), and an optional expiry
  (must be in the future — the picker's local time is sent as an absolute
  instant).
- **Copy the plaintext key exactly once.** It appears only in the create
  response, with a Copy button; the server stores just its SHA-256 hash plus a
  12-character display prefix for identification. Dismiss the banner and it is
  gone for good.
- **Review every key** in a table: name, `prefix…`, owning user, status chip
  (active / disabled / expired), created, expires, and last-used timestamps.
  The page — like the whole admin console — is administrator-only, so the
  table shows every key; a non-admin calling the API directly sees only
  their own.
- **Disable and re-enable a key** without deleting it — a disabled key fails
  authentication immediately but keeps its record.
- **Delete a key** (with a confirmation prompt); anything using it loses access
  immediately.

## How a key authenticates

A key is `ftk_` plus 32 random bytes (base64url). Callers present it in any of
three ways:

- `X-API-Key: ftk_…`
- `Authorization: Bearer ftk_…`
- `Authentication-Token: ftk_…` (the OpenTAKServer-compatibility header)

The server resolves the key to its owning user **at request time**: the key
acts as that user with the user's *current* role, so a role change applies to
the key instantly, and a key dies with a disabled or deleted account. Expired
and disabled keys are rejected outright. The last-used timestamp is advisory
and written at most once per minute. Every create, rename, disable, and delete
is recorded in the audit log, and you can exercise a key live in the built-in
Swagger UI at `/api/docs`.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/apikeys` | List keys newest-first. Admins see all; other callers see only their own. |
| POST | `/api/apikeys` | Create a key (`{ "name", "username"?, "expiresAt"? }`). Returns the plaintext `key` once; 403 if a non-admin names another user, 400 for a missing name, unknown user, or past expiry. |
| PATCH | `/api/apikeys/{id}` | Rename and/or set `disabled` (`{ "name"?, "disabled"? }`). |
| DELETE | `/api/apikeys/{id}` | Delete the key; returns 204. |

All endpoints require an authenticated bearer token or API key. Any
authenticated user manages their own keys; the `administrator` role is needed
to see or modify other users' keys (a non-admin gets 404 for a foreign key id)
and to create keys for another user.

## Related

- [Users](./users.md) — the accounts keys belong to; a key inherits its user's role.
- [Access Control](./access-control.md) — what the key's user may do once authenticated.
- [Docs](./docs.md) — the in-console documentation browser.
- [Development](./development.md) — tooling for building against the REST API.
