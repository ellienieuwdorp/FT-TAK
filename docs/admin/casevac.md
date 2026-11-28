# CasEvac

> Admin console → **CasEvac** — `/admin/casevac`

CasEvac (casualty evacuation) requests are the TAK version of the military
9-line MEDEVAC report: a fixed set of fields — location, urgency, patient
count, landing-zone marking, radio frequency — that tells an evac crew what
they are flying into. This page lists every CasEvac the server has seen,
whether raised by an EUD (End User Device — an ATAK/iTAK/WinTAK client) or
from this console, and lets an operator raise a new one that opens as a native
9-line on connected ATAK devices.

![CasEvac](../screenshots/admin/casevac.png)

## What you can do

- **List all CasEvac reports**, newest first, with title, callsign, an urgency
  chip (Urgent / Priority / Routine, derived from the 9-line's
  `urgent`/`priority`/`routine` flags), HLZ (helicopter landing zone) marking,
  location, and time.
- **Open a report's detail** to see the complete 9-line attribute map exactly
  as received, plus the ZMIST casualty block (zap number, mechanism of injury,
  injuries, signs, treatment) when the sending device attached one.
- **Raise a CasEvac** with a title (required), latitude/longitude, one urgency
  level (defaults to Priority), ambulatory / litter / hoist-required flags,
  HLZ marking, friendlies, and frequency — plus arbitrary custom key/value
  fields for anything else the 9-line needs (e.g. `obstacles`).
- **Delete a report**, after a confirmation prompt. The server also emits a
  force-delete CoT so subscribed TAK clients drop the marker too.

## How a web-raised CasEvac travels

The server does not write the report straight into a table. POST builds a real
`b-r-f-h-c` CoT (Cursor on Target) event — the 9-line fields become attributes
on its `<_medevac_>` detail element, with a 24-hour stale time — and pushes it
through the normal ingest path, so it fans out to every connected EUD (ATAK
opens its native 9-line view) and projects back into the server's CasEvac
store on the round trip. The same projection catches **any** incoming CoT
carrying a `<_medevac_>` detail, not just the `b-r-f-h-c` type, because ATAK's
exact event type varies by version. Reports persist in a JSON file under the
data directory (`typedcot/casevac.json`), so they survive a restart.

Deleting works the same way in reverse: the server emits a `t-x-d-d`
(force-delete) CoT referencing the report's UID, removes the event from the
CoT store, and drops the projected record.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/casevac` | List all CasEvac reports, newest first. |
| GET | `/api/casevac/{uid}` | Fetch one report by UID; 404 if unknown. |
| POST | `/api/casevac` | Raise a CasEvac (`{ title, lat, lon, senderUid?, fields }` where `fields` is the 9-line string map). 400 `{ "error": "title is required" }` on a blank title, 400 `"lat/lon out of range"` outside ±90/±180; returns `{ uid }`. |
| DELETE | `/api/casevac/{uid}` | Delete the report and broadcast a force-delete CoT; returns `{ deleted: uid }`. |

All endpoints require an authenticated bearer token or API key. CasEvac is an
operator surface, so writes are deliberately **not** restricted to the
administrator role — any authenticated user can raise or delete a report.

## Related

- [Alerts](./alerts.md) — emergency beacons (`b-a-*` CoT), handled by the same
  typed-CoT projection.
- [Security Map](./security-map.md) — the live map where reports and beacons
  appear in context.
- [EUDs](./euds.md) — the connected devices that send and receive CasEvac
  events.
