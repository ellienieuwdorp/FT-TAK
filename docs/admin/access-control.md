# Access Control

> Admin console → **Access Control** — `/admin/access`

This page decides who talks to whom. It manages **channels** (routing lanes for
CoT — Cursor-on-Target, the event format TAK devices exchange), **groups** of
users, and each user's channel grants. Reach for it when you need to segment
traffic — e.g. keep BLUE-TEAM positions off RED-TEAM devices.

![Access Control](../screenshots/admin/access-control.png)

## What you can do

- **Create and delete channels.** A channel is a lane: an event flows from A to
  B only if A has **OUT** (send into) and B has **IN** (receive from) on a
  shared channel. Names must be unique (duplicate creates return 409); deleting
  a channel also removes every **direct user grant** that references it — group
  grants pointing at the deleted name are left in place (and keep routing)
  until you switch them off on the group. The built-in default channel
  `__ANON__` cannot be deleted.
- **Create and delete groups**, add or remove members, and grant the group
  IN/OUT on each channel. Every member inherits the group's grants.
- **Toggle per-user direct grants** — an IN/OUT pair per user per channel.
  Turning both off removes the grant entirely.
- **Read each user's effective channels**, computed as direct grants ∪ the
  grants of every group they belong to, shown per user as
  `CHANNEL(IN/OUT)` chips.
- **See each user's web-console role** (administrator / operator / viewer).
  The role governs console access only — it plays no part in CoT routing.
- Every change refreshes the in-memory routing table immediately, so fan-out
  reflects it live — connected EUDs (End User Devices — the phones/tablets
  running ATAK) do not need to reconnect.

## How routing resolves

Grants are keyed by the identity a connection presents: the login username,
which is also the client-certificate CN an EUD authenticates with. For each
direction (IN and OUT) separately:

- A user with **no assigned channel** in a direction falls back to the default
  broadcast channel `__ANON__` there — an unconfigured server broadcasts
  everything to everyone, and a one-directional assignment never fully mutes
  anyone.
- A user **with** assignments routes only on those channels in that direction.

So the moment you grant a user (or one of their groups) OUT on any channel,
their traffic stops reaching `__ANON__` listeners; the page shows
"Default broadcast (`__ANON__`)" for users with no grants at all.

## API

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/channels` | List channels. Admins see all; other callers see only channels their own subscriptions cover. |
| POST | `/api/channels` | Create a channel (`{ "name", "description" }`); 409 if the name exists. |
| DELETE | `/api/channels/{name}` | Delete a channel and every direct user grant referencing it (group grants are left in place); `__ANON__` is refused. |
| GET | `/api/channels/subscriptions` | Full direct-grant matrix: `[{ username, channel, canIn, canOut }]`. |
| PUT | `/api/users/{username}/channels/{channel}` | Set a user's direct grant (`{ "canIn", "canOut" }`); both `false` deletes it. |
| GET | `/api/teams` | List groups with `members` and `channels` (each `{ channel, canIn, canOut }`). |
| POST | `/api/teams` | Create a group (`{ "name", "description" }`); 409 if the name exists. |
| DELETE | `/api/teams/{name}` | Delete a group plus its members and channel grants. |
| PUT | `/api/teams/{name}/members/{username}` | Add a user to a group (idempotent). |
| DELETE | `/api/teams/{name}/members/{username}` | Remove a user from a group. |
| PUT | `/api/teams/{name}/channels/{channel}` | Set a group's channel grant (`{ "canIn", "canOut" }`); both `false` deletes it. |
| GET | `/api/users` | List user accounts (the page uses usernames and roles). |

All endpoints require a valid bearer token or API key. `GET /api/users` and
`PUT /api/users/{username}/channels/{channel}` additionally require the
`administrator` role; the other channel and group routes accept any
authenticated caller, with `GET /api/channels` scoped to the caller's own
channels when they are not an administrator.

## Related

- [Users](./users.md) — create accounts and set the web-console role shown here.
- [EUDs](./euds.md) — the devices whose traffic these channels route.
- [API Keys](./api-keys.md) — alternative credential accepted by these endpoints.
- [Certificates](./certificates.md) — the client certificates whose CN is the routing identity.
