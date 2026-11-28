# Data Sync (Marti Mission API) — implementation plan

Working notes for the Data Sync phase. Rule of the house: **when in doubt,
match the established TAK-server wire format exactly.**

## Already in FT-TAK (`MartiEndpoints.cs`)
- `GET /Marti/api/missions` (list), `GET/DELETE /Marti/api/missions/{name}`
- `PUT/DELETE /Marti/api/missions/{name}/subscription`, `GET …/subscriptions`, `GET …/subscriptions/roles` (partial/stub)
- `GET …/changes`, `GET …/cot` (stub)
- Missions admin CRUD via `/api` + web admin page (create/list)

## Missing — mission surface (build in this order)
1. `PUT|POST /Marti/api/missions/{name}` — **mission create via ATAK** (body:
   description/tool/password/defaultRole query params; returns the standard
   mission JSON envelope `{version,type,data:[…]}`; announce with a `t-x-m-n`
   new-mission CoT broadcast).
2. Per-mission **token** (JWT signed with the server key) — ATAK sends it as
   `Authorization: Bearer` on later mission calls; FT-TAK can mint opaque
   tokens in the missions store if JWT is overkill, but the expected claim
   fields are `{jti: subscription uid, iat, sub: eud uid, iss: mission name}`.
3. `PUT /Marti/api/missions/{name}/subscription` full semantics: password check,
   role assignment (`MISSION_OWNER` for creator), returns token envelope.
4. **Changes feed**: every mission mutation records a `MissionChange`
   (CREATE_MISSION / ADD_CONTENT / REMOVE_CONTENT / CREATE_DATA_FEED …, with
   timestamp, creatorUid, contentResource/uid details). `GET …/changes` returns
   the standard change JSON; `squashed=false` param.
5. **Mission CoT feed**: CoT events sent by subscribers while "in" a mission
   (dest `<marti><dest mission="name"/>`) are stored per-mission;
   `GET …/cot` returns `<events>` XML document of current mission CoT.
   Fan-out: mission CoT goes ONLY to that mission's subscribers (extends the
   Marti dest routing already in `CotStreamConnection`: handle
   `<dest mission="…">` by checking the connection's subscribed missions).
6. **Content**: `POST /Marti/sync/upload` (+ `missionupload`) stores a blob
   (hash-addressed — reuse the existing data-package blob store),
   `PUT|DELETE /Marti/api/missions/{name}/contents` associates/removes
   `{hashes:[…]}`, recording ADD_CONTENT/REMOVE_CONTENT changes and notifying
   subscribers with a mission-change CoT. `GET|HEAD /Marti/sync/content?hash=`
   serves it; `GET /Marti/sync/missionquery?hash=` → 200/404 presence check;
   `GET /Marti/api/sync/search` + `/Marti/sync/search`.
7. **Invitations**: `PUT|DELETE …/invite/{type}/{invitee}`, `POST …/invite`,
   `GET …/invitations` (+ `t-x-m-i` invitation CoT to the invitee via dest
   routing).
8. Roles: `PUT …/role` (change an EUD's role), `GET …/role`, keywords
   (`PUT …/keywords`), password (`PUT|DELETE …/password`), logs
   (`POST /Marti/api/missions/logs/entries`, `GET …/log`), guid-based aliases
   for every route (ATAK uses `missions/guid/{guid}/…` heavily), layers stub.

## FT-TAK design decisions
- New EF entities would need migrations (EnsureCreated limitation) → use the
  existing tables where possible (`missions`, `mission_subscriptions`) and the
  JSON-file repository pattern (`JsonFileRepository<T>`) for mission changes,
  contents, invitations, and tokens (same zero-migration approach as device
  profiles / update server). Volume is low; correctness over throughput.
- Mission GUID: derive stable `Guid` per mission (hash of name) or store in the
  mission JSON sidecar; every name route gets a guid alias.
- Mission-change CoT notifications reuse `CotFactory` + broker publish, with the
  subscriber-set dest filtering from item 5.

## Order of execution
1. Mission create (ATAK PUT) + response envelope + tokens + subscription flow.
2. Changes journal + changes endpoint.
3. Content upload/associate/serve + missionquery + search.
4. Mission CoT feed + dest-mission routing in the stream.
5. Invitations + roles + password + keywords + logs + guid aliases.
6. Admin UI: missions page gains subscriptions/contents/changes views.

## After Data Sync (user roadmap)
→ **Groups/Teams**: user↔group↔role assignment, channel-scoped CoT routing
(TAK Server "channels" semantics: in/out groups per connection, filtered
fan-out), group-scoped data package / mission visibility.
