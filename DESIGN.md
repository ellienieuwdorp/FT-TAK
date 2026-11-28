# FT-TAK — Frost Technologies Team Awareness Kit Server

A ground-up C#/.NET 9 TAK server: a Domain-Driven, CQRS backend with a full
browser TAK client front end. Wire-compatible with ATAK, iTAK, WinTAK, TAKAware,
TAKX, CloudTAK and PyTAK. Shares the Frost control-surface design language and
Clean-Architecture conventions of FT-ESS.

## Architecture (DDD, C#/.NET 9)

Four projects, strict dependency direction `Api → Infrastructure → Application → Domain`
(the Domain depends on nothing). Identical layering, `net9.0`, `Nullable` +
`ImplicitUsings`, minimal-API + SignalR + hosted-service composition as FT-ESS.

```
src/
  FrostTak.Domain          pure domain, no dependencies — one folder per bounded context
    Cot/           CotEvent, CotPoint, CotType/Affiliation, CotXmlParser  [built]
    Presence/      Eud (device identity + last-known presence)            [built]
    Geo/           Point, Marker, RangeBearing, CasEvac/ZMIST, CITrap
    Missions/      Mission, MissionChange, MissionContent, MissionRole, …
    Groups/        Group, Channel, access/visibility rules
    Chat/          GeoChat, Chatroom, Alert
    Identity/      User, Role, Credential value objects
    Pki/           Certificate, CertificateSigningRequest, trust chain
  FrostTak.Application     depends only on Domain
    Cqrs/          ICommand/IQuery + handler contracts (no mediator)      [built]
    Abstractions/  ISystemClock                                           [built]
    Ports/         ICotStore, IPresenceStore, + stores/gateways per ctx   [built: cot/presence]
    Messaging/     ICotBroker, CotEnvelope, ICotSubscription              [built]
    Cot/           IngestCotCommand(+Handler), GetRecentCotQuery(+Handler)[built]
    Presence/      GetOnlineEudsQuery(+Handler)                           [built]
    Options/       FtTakOptions (bound from the "FtTak" config section)   [built]
  FrostTak.Infrastructure  adapters, EF Core (SQLite default / Npgsql)
    Persistence/   TakDbContext, EfCotStore, EfPresenceStore             [built]
    Messaging/     InProcessCotBroker (RabbitMqCotBroker later)          [built: in-proc]
    TakProto/      TakProtocolCodec (TakMessage <-> CotEvent)            [built]
    Protos/        TAK v1 proto graph, compiled via Grpc.Tools          [built]
    Pki/           DevCertificateAuthority (CA + server cert)            [built: dev]
    Mesh/  Video/  Federation/  …                                        (per adapter)
    SystemClock.cs                                                       [built]
  FrostTak.Api             composition root: Program.cs wires DI explicitly
    Transports/      CotStreamConnection (XML+auth+ping+protobuf+fanout) [built]
    HostedServices/  TakTcpListenerService :8087, TakTlsListenerService :8089 [built]
    Hubs/            CotHub (/hub/cot)                                   [built]
    Realtime/        CotSignalRBroadcaster, CotFrameDto                  [built]
    CotEndpoints.cs  /api/health, /api/cot/recent, /api/euds, POST /api/cot [built]
tests/
  FrostTak.Domain.Tests    xUnit — CoT parsing + presence folding        [built, 13 green]
  FrostTak.Protocol.Tests  xUnit — framing + negotiation + codec         [built, 17 green]
frontend/                  Vite + React 18 + MapLibre + SignalR, FT-TAK theme  (phase 8)
docker/  docker-compose.yml   sim-first, zero-secret `docker compose up`       (later)
```

## CQRS

Commands mutate, queries read, each handled by exactly one typed handler
(`ICommandHandler<TCommand,TResult>` / `IQueryHandler<TQuery,TResult>` in
`Application/Cqrs`). Handlers are plain DI services wired explicitly in
`Program.cs` — no MediatR/reflection, matching FT-ESS's hand-wired style while
keeping the read/write split the user asked for. Every ingestion transport (TCP,
mTLS, UDP, HTTP inject) funnels into the **same** `IngestCotCommand`, so wire
behaviour cannot drift between entry points.

## The beating heart: CoT ingestion (built & verified)

A TAK client is, at bottom, something that streams Cursor-on-Target
`<event>…</event>` documents and expects to receive everyone else's. The
vertical slice proves that path end to end:

```
TCP :8087 ──frame </event>──▶ IngestCotCommand ──▶ CotXmlParser (Domain)
                                     │
                     ┌───────────────┼────────────────┐
                     ▼               ▼                ▼
                ICotStore      IPresenceStore     ICotBroker
              (EF persist)   (fold EUD presence) (fan-out bus)
                                                      │
                         ┌────────────────────────────┼───────────────┐
                         ▼                                             ▼
             other TCP clients (RawXml, never self-echo)     CotSignalRBroadcaster
                                                               → /hub/cot "cot" frame
```

Verified with two live TCP clients: client A's event reaches client B (and vice
versa), neither is echoed its own event, both are persisted (`GET /api/cot/recent`),
the friendly self-position report updates presence (`GET /api/euds`, 5-min online
window), and `POST /api/cot` injects through the identical CQRS path. `DateTimeOffset`
is stored as UTC ticks so the online-window query translates on SQLite and Postgres.

## TAK wire protocol (Phase 1 built & verified)

One `CotStreamConnection` drives every transport; listeners only differ in how
they obtain the duplex stream.

- **XML framing:** events delimited on `</event>` / `</auth>`, prolog stripped,
  512 KB frame cap. Outbound fan-out re-emits the stored `RawXml` verbatim. ✅
- **Keep-alive:** `t-x-c-t` ping answered with a `t-x-c-t-r` pong. ✅
- **mTLS (:8089):** `SslStream` server auth with the dev CA's server cert,
  client certificate requested (mutual TLS), CN logged. Full chain validation
  against the enrollment CA lands in Phase 2; the connection core is shared with
  the plaintext listener. ✅
- **TAK Protocol v1 (protobuf):** server announces `t-x-takp-v`
  (`<TakProtocolSupport version="1"/>`), client requests `t-x-takp-q`, server
  confirms `t-x-takp-r`, then both switch to `0xbf <varint len> <TakMessage>`.
  Protos compiled from `Protos/*.proto` via `Grpc.Tools`; `TakProtocolCodec`
  maps `TakMessage` ↔ domain `CotEvent` (rebuilding valid `RawXml` so protobuf
  events still fan out to XML clients). Verified against an independently
  hand-encoded `TakMessage`. ✅
- **UDP mesh (:6969 multicast):** `0xbf <ver> 0xbf <TakMessage>`, connectionless — next.

## Bounded contexts

| Context | Domain | Application (CQRS) | Infra adapters | Api |
|---|---|---|---|---|
| **Messaging/CoT** ✅ | CotEvent, CotPoint, CotType | IngestCot, GetRecentCot | EfCotStore, In-proc/RabbitMQ broker | TCP/mTLS/UDP listeners, CotHub |
| **Presence/EUD** ✅ | Eud, EudStats | GetOnlineEuds, UpsertPresence | EfPresenceStore | /api/euds, contacts Marti |
| **Chat** | GeoChat, Chatroom, Alert | SendGeoChat, RaiseAlert | EfChatStore | chat/alert endpoints |
| **Geospatial** | Marker, RangeBearing, CasEvac, CITrap | PlaceMarker, FileCasEvac | EfGeoStore (PostGIS) | marker/casevac/citrap API |
| **Missions/DataSync** | Mission, MissionChange, MissionContent, MissionRole | Create/Subscribe/AppendChange | EfMissionStore | mission Marti + REST API |
| **DataPackages** | DataPackage, Manifest | Upload/GetByHash | Blob store | data-package Marti/REST |
| **Groups/Channels** | Group, Channel, Membership | CreateGroup, Authorize | EfGroupStore | group Marti/REST |
| **Identity/Access** | User, Role, Credential | authn/authz policies | ASP.NET Core Identity, LDAP | user/token/ldap API |
| **PKI/Certs** | Certificate, Csr, DeviceProfile | IssueCert, EnrollDevice | BouncyCastle CA store | cert-enrollment Marti |
| **Video** | VideoStream, Recording | Register/List streams | MediaMTX client | video Marti/REST |
| **Meshtastic** | MeshNode | Bridge in/out | Meshtastic serial/MQTT | meshtastic API |
| **Federation** | Federate, FederationLink | Connect/Route | gRPC/TLS fed client | federation API |
| **Plugins** | PluginDescriptor | Enable/Disable | assembly loader | plugin API |

(✅ = implemented in this slice.)

## Configuration & run modes

`FtTakOptions` binds from the `FtTak` appsettings section, overlaid by a writable
`{DataDir}/settings.json` (UI-saved settings win — same layering as FT-ESS). DB
provider is `sqlite` (zero-dependency default) or `postgres`. A `Mode = sim|live`
switch (per-adapter by DI registration) will let `docker compose up` run with no
hardware/secrets, exactly as FT-ESS does.

## Web client (Vite + React + MapLibre + SignalR)

Two surfaces in one SPA, gated by the role from `/api/me`:

- **Operator view (users)** — a full-bleed MapLibre satellite map with
  affiliation-coloured EUD/CoT markers and a TacSync-style right panel
  (MEMBERS roster + MARKERS) and bottom chat. Live via `/hub/cot` (`cot`
  frames), with `/api/euds` + `/api/cot/recent` as the poll fallback.
- **Admin console (admins)** — left-nav console: Dashboard
  (`/api/stats`), Devices, and create/list managers for **Missions**,
  **Federations**, **Data Packages** (RBAC-scoped), **Access Control**
  (groups + roles) and **Plugins** (backend + frontend).

Theme is the Frost control-surface language shared with FT-ESS and MANET//CTRL:
near-black teal-tinted surfaces (`--surface-page #0f1114`, `--surface-panel #15171b`),
teal brand `#00928f` (hover `#269d9d`), fonts **Bitter** / **Source Sans Pro** /
**Lato** (uppercase labels). `docker compose` adds an nginx `web` service that
serves the build and proxies `/api` + `/hub` to the api container.

## Admin contexts (CRUD today, deepening per phase)

`Missions`, `Federation`, `DataPackages`, `Access` (Group/Role) and `Plugins`
are plain domain entities persisted through one generic `IAdminStore<T>` +
`EfAdminStore<T>`, exposed as create/list REST under `/api`. This gives admins
working create/list now; each context graduates to its own rich CQRS handlers +
ports when its real behaviour lands (mission subscriptions/Data-Sync API,
federation connect/routing, data-package blob sync + RBAC enforcement, plugin
loading).

## Build roadmap

0. **CoT ingestion slice** — ✅ done.
1. **TAK transports** — ✅ mTLS :8089 + dev CA, TAK Protocol v1 protobuf codec +
   negotiation, keep-alive, shared connection core. (UDP mesh still to come.)
2. **Identity & PKI** — ASP.NET Core Identity, CA, client-cert enrollment, device profiles.
3. **Groups & channels** — membership + CoT routing/visibility by group.
4. **Geospatial & chat** — markers, range/bearing, CasEvac/ZMIST, GeoChat, alerts.
5. **Missions / Data Sync** — the large Mission API (subscriptions, changes, contents, roles, logs).
6. **Data packages** — hash-addressed upload/download + manifests.
7. **Video / Meshtastic / Federation / Plugins.**
8. **Frontend** — full browser TAK client, FT-TAK theme.
   Cross-cutting: RabbitMQ-backed `ICotBroker` for multi-node; PostGIS for geo.

## Risks

- **Wire compatibility** — protobuf framing + protocol negotiation must match real
  ATAK/WinTAK byte-for-byte; drive against actual clients each phase.
- **mTLS / CA** — enrollment and the trust chain are security-critical; match
  established TAK-server CA semantics exactly.
- **Mission Data Sync** — the richest, most stateful API; fidelity matters for ATAK.
- **Federation** — server-to-server protocol/version negotiation.

## Testing & verification

- Domain tests: xUnit (CoT parsing, presence folding) — 13 green.
- Slice e2e: start the Api, connect two TCP clients, assert fan-out + persistence
  + presence + HTTP inject (scripted). Each future phase adds its own e2e drive.
