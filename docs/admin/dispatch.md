# Dispatch

> Admin console → **Dispatch** — `/admin/dispatch`

![Dispatch](../screenshots/admin/dispatch.png)

Per-**device** channel control. [Access Control](./access-control.md) grants
channels to **users**; Dispatch lets an operator exclude a single **EUD** (end-
user device — an ATAK/iTAK/WinTAK client) from a channel its owner otherwise
holds, without touching the account-level grant that every other device and the
web view keep routing on. Reach for this page to silence one device on a channel
it shouldn't currently be on — e.g. a radio handed to a different role for a
shift — and to watch, live, when a device re-selects a channel from its own
ATAK list.

## What you can do

- **Tune a device in/out of a channel** — each device lists the channels its
  **owner** effectively holds (direct grants ∪ group grants ∪ the `__ANON__`
  default lane), with an **IN** and **OUT** toggle per channel. Turning one off
  excludes just that device from that direction; the owner's account grant is
  untouched. A direction the owner holds no grant in at all is shown disabled.
- **See channel changes live** — the **Recent channel activity** feed shows both
  admin dispatch overrides (`DISPATCH`) and a device re-selecting a channel from
  ATAK itself (`DEVICE`), so an exclusion and the device undoing it both appear
  as they happen.
- **Filter the roster** — search devices by callsign, UID, or owner.

A device needs a **bound owner** — an enrollment roster entry linking it to a
user account — to be tunable; devices carry no identity of their own, so an
unbound device shows "tuning unavailable".

## My Devices (operator Channels panel)

The operator map's **Channels** panel also carries a **My Devices** section (in
the roster Comms tab). It lists the EUDs registered to the signed-in user and,
per device, the same per-channel **IN/OUT** toggles — dispatching to that
physical device through the same write the admin Dispatch page uses. A separate
**This Browser** row tunes only the current web session (self-service, any
user); the device rows tune the physical device and so require the
**administrator** role server-side.

## How tuning works

Channel membership is **read** from the same effective-grant computation as
Access Control — it is never written here. Dispatch only writes the per-device
**mute overlay**: `PUT /api/devices/{uid}/channels/{channel}`, which applies the
same toggle the self-service web tuner uses, admin-initiated. The server rejects
a channel the owner holds in neither direction, refreshes routing, and records a
`channel.dispatch` audit entry. The device can still re-select the channel from
ATAK afterward — that re-selection lands as a `channel.toggle` entry (keyed to
the device UID), which is what the activity feed surfaces live.

## API

| Method | Path | Description |
|--------|------|-------------|
| PUT | `/api/devices/{uid}/channels/{channel}` | Tune one device in/out of a channel (`{ username, in?, out? }`). 400 without a username or any direction; 404 if the owner holds no grant there. |
| GET | `/api/channels/subscriptions` | Full matrix: user `subscriptions` + per-device `deviceMutes`. |
| GET | `/api/euds?includeStale=true` · `/api/eud` | Live presence roster + the OTS roster that binds each device to its owner. |
| GET | `/api/channels/all` · `/api/teams` | Channels and teams, to compute effective grants. |

The device-tune write and `GET /api/channels/subscriptions` require the
**administrator** role (403 otherwise). The self-service **This Browser** tuner
instead uses `PUT /api/channels/mine/{channel}`, available to any authenticated
user. Dispatch writes are recorded in the audit log (`channel.dispatch`).

## Related

- [Access Control](./access-control.md) — the user/group channel grants Dispatch overlays.
- [EUDs](./euds.md) — the device roster and owner bindings.
- [Users](./users.md) — the accounts a device must be bound to before it can be tuned.
