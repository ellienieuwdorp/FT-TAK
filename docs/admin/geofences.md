# Geofences

> Admin console → **Geofences** — `/admin/geofences`

Geofences are server-side monitored regions — the capability stock TAK clients
lack, since an ATAK fence only watches the device it was drawn on. The server
tests every live position report (EUDs — End User Devices such as ATAK/iTAK/
WinTAK — and plugin tracks like AIS vessels or ADS-B aircraft) against each
active fence and records every qualifying boundary crossing. Reach for this
page to stand up a circular fence around a point of interest, choose which
channel gets alerted on a breach, or review and retire existing fences.

![Geofences](../screenshots/admin/geofences.png)

## What you can do

- **Create a circular geofence**: name (required), centre latitude/longitude,
  radius in metres (must be positive), a trigger — enter & exit, enter only,
  or exit only — and an active flag. The fence is evaluated immediately and
  its ring is pushed to connected TAK clients.
- **Choose where crossings go.** Every crossing matching the trigger is
  recorded in the COT EVENTS feed (`geofence-enter` at warn level,
  `geofence-exit` at info). Optionally
  pick a channel from the dropdown: the fence then also broadcasts a native
  TAK emergency (a `b-a-g` CoT — Cursor on Target — event) scoped to that
  channel, so ATAK/WinTAK users on it get a proper alert.
- **List all fences** in a table: name, shape, region (centre + radius for
  circles, vertex count for polygons), trigger, alert channel(s), active
  flag, and creation time.
- **Edit a fence in place.** The table's **Edit** button loads the fence into
  the form at the top of the page. Change its name, radius (circles only),
  trigger, alert channel, or active flag, then **Save Changes** (or **Cancel**
  to back out). Centre and shape are locked while editing — to move a fence,
  redraw or redrag it on the operator map instead. Saving republishes the
  updated ring to TAK clients immediately (deactivating force-removes it).
- **Delete a fence** after a confirmation prompt. The server also drops any
  per-user web zone-alert opt-ins for it and force-removes the drawn ring
  from TAK clients (`t-x-d-d`).
- **Polygon fences come in through the API, not a form.** The operator map's
  geofence rail tool also creates circles (click the centre, click again to
  set the radius); a polygon fence is created by POSTing its ring (at least 3
  vertices) to `/api/geofences`. Polygon fences appear in this table and can
  be deleted here.

## How a fence behaves

The `GeofenceEvaluatorService` subscribes to the CoT bus and tracks each
(fence, uid) in/out state in memory, so only *transitions* fire — a unit
sitting inside a fence does not re-alert on every position report. Control,
chat, drawing-shape, and 0/0 points are skipped; an object first seen already
inside counts as an enter.

Active fences are also published to every TAK client as amber CoT drawing
shapes (circle `u-d-c-c`, polygon `u-d-f`), re-emitted every 5 minutes as
live-only frames with a 15-minute stale, so a freshly connected ATAK renders
the rings within one cycle and a missed delete self-heals. Creating, editing,
or deleting a fence triggers an immediate republish. Fences are JSON-file
backed under the server data directory (`geofences/geofences.json`) and
reloaded on change.

## API

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/geofences` | List all fences, sorted by name. |
| POST | `/api/geofences` | Create a fence (`circle` or `polygon`). 400 `{ "error": … }` on a blank name, unknown shape, non-positive circle radius, or a polygon with fewer than 3 vertices. Returns the created fence and republishes rings. |
| PUT | `/api/geofences/{id}` | Partial update: name, active, trigger, watch/alert groups, radius (circles only). 404 if unknown. Behind this page's **Edit** button and the map's fence editor; republishes rings. |
| DELETE | `/api/geofences/{id}` | Delete the fence, its zone-alert opt-ins, and its ring on TAK clients. 404 if unknown. |
| POST | `/api/geofences/{id}/broadcast` | Re-send all fence shapes to TAK clients now (the map's "Send to ATAK"). |
| GET | `/api/geofences/notify` | Fence ids the current user opted into web zone alerts for. |
| PUT | `/api/geofences/{id}/notify` | Opt the current user in to web zone alerts for one fence. |
| DELETE | `/api/geofences/{id}/notify` | Remove the current user's opt-in. |
| GET | `/api/channels` | Channels (CoT pub/sub scopes) — populates the alert-channel dropdown. |

All endpoints require an authenticated bearer token or `ftk_` API key.
Geofences are an operator surface, so writes are deliberately **not**
restricted to the administrator role — any authenticated user can create,
edit, or delete fences. Create, update, delete, and broadcast are recorded in
the audit log.

## Related

- [Alerts](./alerts.md) — TAK emergencies; a fence with an alert channel
  broadcasts one on every qualifying crossing.
- [Security Map](./security-map.md) — the operator map where fences can also
  be drawn, edited, and re-sent to ATAK.
- [EUDs](./euds.md) — the devices whose positions fences evaluate.
- [Plugins](../PLUGINS.md) — plugin tracks (AIS, ADS-B) are evaluated against
  fences too.
