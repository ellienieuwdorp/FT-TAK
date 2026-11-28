# Alerts

> Admin console → **Alerts** — `/admin/alerts`

Alerts are TAK **emergency beacons**: CoT (Cursor on Target) events with a
`b-a-*` type that an EUD (End User Device — ATAK/iTAK/WinTAK client) sends when
a user triggers an emergency, or that the server raises itself on a geofence
breach. This page is the live emergency board — reach for it when a beacon
fires and you need to see who, what kind, and where, or to stand an alert down
once it is resolved.

![Alerts](../screenshots/admin/alerts.png)

## What you can do

- **Watch alerts live.** The table auto-refreshes every 5 seconds; the page
  header shows the active count and active rows are highlighted.
- **See every alert, active and cleared.** Columns: callsign (falling back to
  the alert's event UID), type, location (lat/lon), status chip (`active` /
  `cleared`), and time. The server sorts active alerts first, then
  most-recent first.
- **Read friendly type labels.** Known `b-a-*` subtypes render as their TAK
  names — `b-a-o-tbl` → *911 Emergency*, `b-a-o-pan` → *Ring The Bell*,
  `b-a-o-opn` → *Troops In Contact*, `b-a-g` → *Geo-fence Breach*,
  `b-a-o-can` → *Cancel Alert*. Suffixed variants resolve by longest known
  prefix (`b-a-o-tbl-xxx` still reads *911 Emergency*); genuinely unknown
  types show the raw type upper-cased.
- **Cancel an active alert**, after a confirmation prompt. Cleared alerts show
  no action.

## Alert lifecycle

Alerts are a projection over the CoT stream, keyed by event UID: any `b-a-*`
event raises (or updates) an alert, and a `b-a-o-can` event with the same UID
marks it cleared — cleared alerts stay in the list rather than disappearing.
The **Cancel** button does not just edit the record: the server builds a real
`b-a-o-can` CoT event at the alert's last known position and pushes it through
the normal ingest pipeline, so connected EUDs receive the cancellation exactly
as if the originating device had stood down, and the projection flips the row
to `cleared` on the round trip. Alerts persist across restarts
(`typedcot/alerts.json` in the server data directory).

Geofence breaches can also land here: a geofence configured with alert
channels emits a `b-a-g` emergency on breach, which this page lists like any
other beacon.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/alerts` | List alerts, active first then newest first. `?activeOnly=true` returns only active ones. |
| POST | `/api/alerts/{uid}/cancel` | Emit a `b-a-o-can` CoT for the alert; returns `{ "cancelled": uid }`, or 400 `{ "error": … }` if ingest rejects it. |

Both endpoints require an authenticated bearer token or API key. Alerts are an
operator surface, so cancelling is deliberately **not** restricted to the
administrator role — any authenticated user can cancel an alert.

## Related

- [Geofences](./geofences.md) — fences whose breaches raise the `b-a-g`
  alerts shown here.
- [CasEvac](./casevac.md) — the other typed-CoT board: casualty-evacuation
  9-line reports.
- [EUDs](./euds.md) — the devices whose emergency buttons raise these beacons.
