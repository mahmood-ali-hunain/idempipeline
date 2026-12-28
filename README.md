# IdemPipeline

Exactly-once business effects for duplicate-prone events, on .NET 10 and PostgreSQL.

[![CI](https://github.com/mahmood-ali-hunain/idempipeline/actions/workflows/ci.yml/badge.svg)](https://github.com/mahmood-ali-hunain/idempipeline/actions/workflows/ci.yml)

## Overview

Webhooks, queue messages and payment callbacks are delivered at least once. Senders retry when an
acknowledgement is slow or lost, users double-click, a process can crash between the database commit and
the publish, and events can arrive out of order. Code that assumes one in-order delivery ends up charging
twice, dropping events, or overwriting new state with stale state.

IdemPipeline accepts at-least-once delivery and makes the processing idempotent, so each business effect is applied
once. It combines idempotency keys, a transactional outbox, consumer inbox deduplication, per-aggregate
ordering and a dead-letter queue with safe replay. Exactly-once *delivery* is not claimed; it is not achievable
when crashes are possible. The guarantee covers effects inside the service's own PostgreSQL database. An external
call is exactly-once only if the external system also honors an idempotency key.

## Screenshots

Captured from the running Docker Compose stack (see [scripts/capture-demo.ps1](scripts/capture-demo.ps1)).

**Readiness probe**

![Readiness probe](docs/screenshots/health-ready.png)

**Prometheus metrics**

![Metrics](docs/screenshots/metrics.png)

**Duplicate request demo** (first POST returns 201, identical retry returns 200 with the cached body, one charge stored)

![Duplicate demo](docs/screenshots/duplicate-demo.png)

## Architecture

```mermaid
flowchart LR
    Client(["Client"])

    subgraph API["IdemPipeline.Api"]
        MW["Idempotency middleware<br/>Idempotency-Key + tenant"]
        CE["POST /api/charges, /api/refunds"]
        RES["POST /api/idempotency/{key}/resolve"]
        RPL["POST /api/dlq/{id}/replay"]
    end

    subgraph PG["PostgreSQL"]
        TX[["One transaction:<br/>IdempotencyKeys + business row + OutboxMessages"]]
        INBOX[("InboxMessages<br/>unique (ConsumerName, MessageId)")]
        SEQ[("AggregateSequences<br/>last applied sequence")]
        DL[("DeadLetterMessages")]
    end

    subgraph BG["Background services"]
        DISP["Outbox dispatcher<br/>FOR UPDATE SKIP LOCKED + lease"]
        PUB["InboxAwareEventPublisher"]
        CONS["Consumers<br/>audit, notification"]
        REC["Reconciliation"]
        PRUNE["Pruning"]
    end

    Client --> MW
    MW --> CE
    MW --> RES
    MW --> RPL
    CE -->|"key + effect + outbox row"| TX
    DISP -->|"claim Pending rows"| TX
    DISP --> PUB
    PUB -->|"1. inbox insert, ON CONFLICT DO NOTHING"| INBOX
    PUB -->|"2. sequence == last + 1?"| SEQ
    PUB -->|"3. apply"| CONS
    PUB -->|"gap or stale: quarantine"| DL
    DISP -->|"attempts exhausted"| DL
    RPL -->|"reset original outbox row to Pending"| TX
    REC -.->|"reads stuck rows"| TX
    PRUNE -.->|"deletes expired rows"| TX
```

Request lifecycle:

1. `POST` reaches the idempotency middleware, which requires `Idempotency-Key` and the tenant.
2. In one database transaction it inserts the key row (unique on `(TenantId, Key)`), applies the business effect
   and writes the outbox row. A duplicate loses on the unique index and gets the stored response or a `409`.
3. The dispatcher claims `Pending` outbox rows with `FOR UPDATE SKIP LOCKED` under a time-limited lease and hands
   them to the publisher.
4. For each consumer the publisher opens a transaction, inserts an inbox row (`ON CONFLICT DO NOTHING`), locks the
   aggregate's sequence row and applies the event only if it is exactly `last + 1`.
5. Out-of-order events and messages that exhaust their attempts go to the dead-letter table. A replay resets the
   original outbox row to `Pending`, so the message goes through steps 3 and 4 again with its original id.

More detail: [docs/DESIGN.md](docs/DESIGN.md).

## Guarantees

| Scenario | Behavior |
|---|---|
| Concurrent duplicate requests | One effect and one outbox row. Losers get the stored response or `409` + `Retry-After`. |
| Same key, different payload | `422`; the old response is never replayed for a different request. |
| Crash mid-transaction | Key, effect and outbox row roll back together; the retry is safe. |
| Crash after commit | The outbox row is already persisted; the dispatcher publishes it after restart (at least once). |
| Redelivered message | The inbox unique index on `(ConsumerName, MessageId)` skips it. |
| Out-of-order events | Quarantined with a reason, never applied and never dropped. |
| Dead-letter replay | Re-enters through dispatcher and inbox; no double apply. |
| Uncertain external outcome | Key is marked `Uncertain`; retries get `409` until an operator calls the resolve endpoint. |
| Multi-tenant isolation | Tenant comes from the API key claim; `X-Tenant-Id` is only cross-checked. |

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Docker.

```bash
docker compose up -d --build
curl http://localhost:5080/health/ready
```

The compose stack runs the API in the Development environment, where `X-Tenant-Id` alone is accepted (see
[Security](#security)). Create a charge, then repeat the same command to see the stored response
(`200` with `Idempotency-Replayed: true`):

```bash
curl -i -X POST http://localhost:5080/api/charges \
  -H "Content-Type: application/json" \
  -H "X-Tenant-Id: acme" -H "Idempotency-Key: pay-42" \
  -d '{"amount": 50.00, "currency": "EUR"}'
```

Outside Development, send `X-Api-Key: <raw key>` instead; the tenant is then taken from the key.

Run the tests (Docker must be running; they start their own Postgres containers):

```bash
dotnet test tests/IdemPipeline.Tests
```

To run the API outside Docker: `docker compose up -d postgres redis`, then
`dotnet run --project src/IdemPipeline.Api` (listens on `http://localhost:5080`).

## API overview

| Endpoint | Role | Purpose |
|---|---|---|
| `POST /api/charges`, `GET /api/charges[/{id}]` | tenant | Create and read charges |
| `POST /api/refunds`, `GET /api/refunds[/{id}]` | tenant | Create and read refunds. The charge must exist for the tenant (404 otherwise), the amount must not exceed it and the currency must match (422) |
| `POST /api/idempotency/{key}/resolve` | tenant | Resolve an `Uncertain` key (`confirmed` or `not-applied`) |
| `GET /api/dlq` | tenant | List dead and quarantined messages |
| `POST /api/dlq/{id}/replay` | admin | Replay a dead letter through the normal path |
| `GET /api/outbox/stuck` | admin | Outbox rows stuck in `Processing` |
| `GET /api/audit` | admin | Audit log of operator actions |
| `GET /health/live`, `GET /health/ready` | anonymous | Liveness; readiness (Postgres, outbox lag) as JSON |
| `GET /metrics` | admin in Production | Prometheus metrics |

All writes require `Idempotency-Key`. Errors are RFC 9457 `application/problem+json`.

**Refunds.** A refund is validated against its charge, but it is its **own aggregate**: its outbox events carry
`AggregateType = "Refund"` and `AggregateId = <refund id>`, so its per-aggregate sequence starts at 1. It is not
sequenced against the Charge's event stream. The cumulative total of several refunds against one charge is not checked.

## Design decisions

- **Unique index as the concurrency primitive.** A check-then-insert on the key races: two requests can both see
  "not exists". `INSERT` against a unique index on `(TenantId, Key)` lets PostgreSQL pick one winner. Redis is never
  in the correctness path.
- **Transactional outbox with a lease-based claim.** The event row commits with the business change. The
  dispatcher claims rows with `FOR UPDATE SKIP LOCKED` and sets a lease (`ProcessingLeaseSeconds`), so a crashed
  worker's rows become claimable again. A reconciliation service reports rows stuck past a multiple of the lease.
- **Per-consumer aggregate sequence plus inbox dedupe.** The inbox insert and the sequence advance share the
  consumer's transaction. Only `last + 1` applies; a gap or stale event rolls back and is quarantined afterwards,
  so the quarantine row survives the rollback.
- **Replay through the idempotency path.** Replay claims the dead letter with an atomic conditional `UPDATE` and
  resets the original outbox row. No handler is called directly.
- **`Uncertain` state for external side effects.** When an endpoint cannot tell whether an external call took
  effect, local rows are rolled back to a savepoint and only the key is committed as `Uncertain`, so a retry cannot
  silently duplicate or contradict the external effect.
- **Pruning that respects dead letters.** Old keys, inbox rows and dispatched outbox rows are deleted on a
  schedule, except outbox rows an unreplayed dead letter still references.
- **Fault injection in Development/Testing only.** `?simulate-failure=true` and `?simulate-uncertain=true` force a
  rollback or an uncertain outcome so the chaos tests can exercise those paths. They require
  `FaultInjection:AllowSimulatedFailure` / `FaultInjection:AllowSimulatedUncertainty`, return `400` otherwise, and
  Production refuses to start with either flag on.

## Security

Summary (details, threat model and OWASP API Top 10 mapping in [docs/SECURITY.md](docs/SECURITY.md)):

- API keys are configured as SHA-256 hashes only and compared in constant time; raw keys are never stored or logged.
- The tenant is a claim of the authenticated key. A mismatching `X-Tenant-Id` returns `403`.
- Roles: `tenant` and `admin`. Replay, outbox inspection, audit and (in Production) metrics are admin-only.
- Per-tenant and per-IP rate limits, request size limits, input validation and security headers are on by default.
- Operator actions (replay, resolve) are written to an audit log in the same transaction as the action.
- Startup guards: in Production the API refuses to start with the header-tenant fallback enabled, no API keys,
  a fault-injection flag on, or the development database password.

## Observability and operations

- OpenTelemetry metrics and traces (meter and source `IdemPipeline`), exported over OTLP when
  `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Counters cover requests, duplicates, conflicts, dispatches, dead letters,
  replays and stuck rows; a histogram records outbox lag.
- Prometheus endpoint at `/metrics` mirroring the main counters (`idempipeline_idempotency_duplicates_total`,
  `idempipeline_outbox_dispatched_total`, and others).
- `/health/live` and `/health/ready` return JSON; readiness checks Postgres and outbox lag
  (`Degraded` above 10, `Unhealthy` above 100 rows unpublished for more than 5 minutes). Check bodies never contain
  exception text.
- Background services: outbox dispatcher, outbox reconciliation, and retention pruning, each configured under its
  own options section in `appsettings.json`.

## Testing

The suite has 69 integration and chaos tests that run against real PostgreSQL in Testcontainers; no database fakes. It passed in three consecutive runs. Categories:

- Idempotency: concurrent duplicates, key reuse, missing headers, uncertain outcomes, refunds
- Outbox dispatcher: lease claim, retries, dead-lettering
- Inbox and ordering: consumer dedupe, quarantine of gaps and stale events, notification consumer
- DLQ: listing and replay without double apply
- Security: API-key auth, tenant isolation, rate limiting, input validation, audit log, startup guards
- Health and pruning
- Chaos: crash mid-transaction, 10 parallel identical requests, dispatcher killed after commit and mid-batch,
  out-of-order delivery, replay, lock timeout

`scripts/loadtest.js` is a [k6](https://k6.io) script with a steady-load scenario and a same-key storm scenario
(one `201`, nine `200` or `409`). With the API running: `k6 run scripts/loadtest.js`. See
[scripts/README.md](scripts/README.md).

## Prior art and comparison

Outbox and inbox libraries exist for .NET (for example MassTransit's transactional outbox and DotNetCore.CAP), and
there are idempotency libraries in other ecosystems. They are generally embedded in a service alongside a message
broker. IdemPipeline is a self-contained service that shows the full chain on one PostgreSQL database and ships no
broker adapter. [docs/COMPARISON.md](docs/COMPARISON.md) compares them based on each project's public
documentation at the time of writing; verify against current docs before relying on it.

## License

MIT. See [LICENSE](LICENSE).
