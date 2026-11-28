# FT-TAK

**Frost Technologies Team Awareness Kit server** — a C#/.NET 9 TAK server
built on Domain-Driven Design and CQRS, with a full browser TAK client
front end. Themed and architected like FT-ESS.

Wire-compatible target clients: ATAK, iTAK, WinTAK, TAKAware, TAKX, CloudTAK, PyTAK.

See [`DESIGN.md`](./DESIGN.md) for the architecture, bounded-context map, and roadmap.

## Status

Foundation + CoT ingestion + the full TAK streaming transport layer are built and
verified end-to-end:

- ✅ Clean Architecture solution (`Domain → Application → Infrastructure → Api`), net9.0
- ✅ Explicit CQRS (typed command/query handlers, no mediator)
- ✅ Plaintext CoT listener (`:8087`) + **mTLS listener (`:8089`)** with a dev CA
- ✅ Full TAK streaming protocol in one shared connection core: `</event>`/`<auth>`
  XML framing, `t-x-c-t` keep-alive, **TAK Protocol v1 protobuf negotiation**
  (`t-x-takp-v/q/r`) and `0xbf`-framed `TakMessage` codec
- ✅ CoT → persistence (EF Core, SQLite/Postgres) → EUD presence → fan-out (re-encoded
  per client to XML or protobuf)
- ✅ Realtime push to the web map over SignalR (`/hub/cot`)
- ✅ REST: `GET /api/health`, `GET /api/cot/recent`, `GET /api/euds`, `POST /api/cot`
- ✅ 30 xUnit tests green (13 domain + 17 protocol); verified against a real TLS
  client and an independently encoded protobuf `TakMessage`

Next: UDP mesh, then identity/PKI enrollment, groups, missions — see the roadmap.

## Quickstart

```bash
# from the repo root
dotnet test                                   # 13 green
dotnet run --project src/FrostTak.Api         # API on :5080 (dev), CoT on :8087

# in another shell — inject a CoT event and read it back
curl -s localhost:5080/api/health
curl -s -X POST localhost:5080/api/cot --data-binary \
  '<event version="2.0" uid="DEMO-1" type="a-f-G-U-C" how="m-g"
     time="2026-01-01T00:00:00Z" start="2026-01-01T00:00:00Z" stale="2026-01-01T00:05:00Z">
     <point lat="51.5" lon="-0.12" hae="42" ce="3" le="9999999"/>
     <detail><contact callsign="DEMO01"/><__group name="Cyan" role="Team Member"/></detail>
   </event>'
curl -s localhost:5080/api/cot/recent
```

Point a real TAK client at `tcp://<host>:8087` (plaintext) to stream live.

## Docker (local dev / test env)

```bash
docker compose up --build -d          # API + Postgres
curl localhost:5080/api/health        # {"status":"ok",...,"provider":"postgres"}
docker compose logs -f api            # follow server logs
docker compose down                   # stop (add -v to wipe the db volume)
```

- `http://localhost:5080` — REST + SignalR (`/hub/cot`)
- `tcp://localhost:8087` — plaintext CoT stream for TAK clients

The compose stack runs against Postgres (the realistic server path); the schema
is created at first boot. For a zero-dependency run use SQLite via
`dotnet run --project src/FrostTak.Api`.

## Layout

```
src/FrostTak.Domain          pure domain (Cot, Presence, …)
src/FrostTak.Application     CQRS handlers, ports, options
src/FrostTak.Infrastructure  EF Core persistence, in-proc broker, clock
src/FrostTak.Api             minimal-API host, TCP listener, SignalR hub
tests/FrostTak.Domain.Tests  xUnit
```

## Configuration

`FtTak` section of `appsettings.json`, overlaid by `{DataDir}/settings.json`:

```json
{ "FtTak": { "DataDir": "data",
    "Database": { "Provider": "sqlite", "ConnectionString": "" },
    "Tcp": { "Enabled": true, "Port": 8087 },
    "PresenceWindowSeconds": 300 } }
```

Set `Database.Provider` to `postgres` with a `ConnectionString` for the server stack.
