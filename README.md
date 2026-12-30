# IdemPipeline

Exactly-once business effects for duplicate-prone events, on .NET 10 and PostgreSQL.

```bash
dotnet add package IdemPipeline --version 0.2.0
```

Package: <https://www.nuget.org/packages/IdemPipeline> (library 0.2.0, `net10.0`). The repository also holds a sample app; the test suite has 108 tests.

> Targets `net10.0` only (see [net8.0 TODO](docs/GETTING-STARTED.md#target-frameworks)).

[![CI](https://github.com/mahmood-ali-hunain/idempipeline/actions/workflows/ci.yml/badge.svg)](https://github.com/mahmood-ali-hunain/idempipeline/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/IdemPipeline.svg)](https://www.nuget.org/packages/IdemPipeline)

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

**Scope.** The repository holds the reusable library (`src/IdemPipeline`) and a sample application (`src/IdemPipeline.Sample`:
charges and refunds, static API keys). The library has no broker adapter and ships no migrations: you generate them from your own
DbContext. The sample is a demonstration, not a payments platform. The known gaps are listed in
[docs/SECURITY.md](docs/SECURITY.md) ("Known limits") and in [docs/DESIGN.md](docs/DESIGN.md).

## Use it in your app

```csharp
// DbContext: register the library's tables next to your own.
protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyIdemPipeline();

// Program.cs
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddIdemPipeline<AppDbContext>();
builder.Services.AddIdemPipelineOutbox();
builder.Services.AddIdemPipelineInbox();
builder.Services.AddIdemPipelineSecurity(o => builder.Configuration.GetSection("Security").Bind(o));
builder.Services.AddIdemPipelineHealthChecks();
// ...
app.UseAuthentication(); app.UseAuthorization();
app.UseIdempotency<AppDbContext>();
app.MapIdemPipelineAdminEndpoints(o => o.RequireAuthorizationPolicy = "Admin");

// In a POST endpoint: write the effect and the event; the middleware's transaction commits both with the key.
db.Charges.Add(charge);
await outbox.WriteAsync(new OutboxEvent("Charge", charge.Id.ToString(), 1, "ChargeCreated", json), ct);
await db.SaveChangesAsync(ct);
```

Full walkthrough: [docs/GETTING-STARTED.md](docs/GETTING-STARTED.md). Extension points (tenant resolution, publishers,
consumers, admin policy): [docs/CUSTOMIZATION.md](docs/CUSTOMIZATION.md). Adding it to an existing app:
[docs/MIGRATION-GUIDE.md](docs/MIGRATION-GUIDE.md). A complete working host: [src/IdemPipeline.Sample](src/IdemPipeline.Sample).

**Using your own transport (broker, HTTP)?** Register it with `AddIdemPipelinePublisher<T>()`, not a plain
`AddScoped<IEventPublisher, T>()`. A plain registration replaces the inbox-aware publisher, so messages are marked
`Dispatched` but no `IInboxConsumer` runs. The helper runs your transport and then the inbox:

```csharp
builder.Services.AddIdemPipelineInbox();
builder.Services.AddIdemPipelinePublisher<BrokerPublisher>();   // BrokerPublisher : IEventPublisher
```

Details and the manual alternative: [docs/CUSTOMIZATION.md](docs/CUSTOMIZATION.md#publishing-ieventpublisher).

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

    subgraph API["Host app (IdemPipeline.Sample)"]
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


### Lifecycle of one charge

The architecture diagram above shows the components. This sequence shows one request through the whole pipeline,
including a duplicate, a failing consumer and an operator replay (names match the code and the tests).

```mermaid
sequenceDiagram
    autonumber
    actor C as Client
    participant A as API + idempotency middleware
    participant DB as PostgreSQL
    participant D as Outbox dispatcher
    participant P as Inbox-aware publisher
    participant K as Consumer
    actor Op as Operator (admin)

    C->>A: POST /api/charges (Idempotency-Key, X-Api-Key)
    A->>DB: BEGIN, INSERT idempotency key (unique on tenant + key)
    A->>DB: INSERT charge + INSERT outbox row (sequence 1)
    A->>DB: store response on the key row, COMMIT
    A-->>C: 201 Created
    C->>A: same POST again (retry)
    A->>DB: INSERT key hits the unique index
    A-->>C: 200 stored response, Idempotency-Replayed true

    loop poll
        D->>DB: claim Pending rows (FOR UPDATE SKIP LOCKED), set lease token
    end
    D->>P: publish(message)
    P->>DB: BEGIN, INSERT inbox row ON CONFLICT DO NOTHING
    alt already in the inbox
        P-->>D: duplicate, skipped
    else new message
        P->>DB: lock aggregate sequence row, check sequence = last + 1
        P->>K: apply effect (same transaction)
        P->>DB: COMMIT
    end
    D->>DB: UPDATE status WHERE lease token still matches

    Note over D,DB: Publish keeps failing: backoff, then dead letter after MaxAttempts
    D->>DB: status DeadLettered + dead-letter row (one transaction)
    Op->>A: POST /api/dlq/{id}/replay
    A->>DB: claim dead letter, reset ORIGINAL outbox row to Pending
    D->>P: publish again, original message id
    P->>DB: inbox + sequence checks again, no double apply
```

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


### Guarantee-to-test map

Every row below is exercised by a test against a real PostgreSQL container. Note on "crash" scenarios: a crash
mid-transaction is simulated with the `?simulate-failure=true` hook (forces a rollback inside the transaction), and a
dispatcher that dies mid-batch is simulated by seeding a `Processing` row whose lease has expired. These tests do not
kill an operating-system process.

| Guarantee | Proving test class | Test |
|---|---|---|
| Concurrent duplicates: one effect, one outbox row | [IdempotentIngestionTests](tests/IdemPipeline.Tests/Idempotency/IdempotentIngestionTests.cs), [ChaosTests](tests/IdemPipeline.Tests/Chaos/ChaosTests.cs), [RefundIdempotencyTests](tests/IdemPipeline.Tests/Idempotency/RefundIdempotencyTests.cs) | `TenConcurrentIdenticalRequests_OnlyOneCharge`, `ConcurrentDuplicates_OnlyOneEffect_AndOutboxMessage` |
| Crash mid-transaction: nothing persists, retry is safe | [ChaosTests](tests/IdemPipeline.Tests/Chaos/ChaosTests.cs), [IdempotentIngestionTests](tests/IdemPipeline.Tests/Idempotency/IdempotentIngestionTests.cs) | `Crash_MidTransaction_RollsBackKeyAndEffect`, `FailedRequest_AllowsRetryWithSameKey` |
| Crash after commit: the outbox row is still published | [ChaosTests](tests/IdemPipeline.Tests/Chaos/ChaosTests.cs), [OutboxFencingTests](tests/IdemPipeline.Tests/Outbox/OutboxFencingTests.cs) | `WorkerKilledAfterCommit_OutboxStillPublishes`, `Dispatcher_LostLease_DoesNotOverwriteDispatchedState` |
| Out-of-order events: quarantined, never applied | [InboxOrderingTests](tests/IdemPipeline.Tests/Inbox/InboxOrderingTests.cs), [ChaosTests](tests/IdemPipeline.Tests/Chaos/ChaosTests.cs) | `OutOfOrderMessage_IsQuarantined_NotApplied`, `OutOfOrder_Quarantined_NotApplied` |
| Replay safety: no double apply, one winner | [DlqReplayTests](tests/IdemPipeline.Tests/Dlq/DlqReplayTests.cs), [ChaosTests](tests/IdemPipeline.Tests/Chaos/ChaosTests.cs), [InboxOrderingTests](tests/IdemPipeline.Tests/Inbox/InboxOrderingTests.cs) | `Replay_DoesNotDoubleApply`, `Replay_ConcurrentCalls_OnlyOneSucceeds`, `Consumer_ProcessesSameMessageOnce` |
| Uncertain outcome: retries blocked until resolved | [UncertainStatusTests](tests/IdemPipeline.Tests/Idempotency/UncertainStatusTests.cs) | `Uncertain_BlocksRetryWith409`, `Resolve_Confirmed_AllowsSubsequentSuccess` |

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

The sample host (`src/IdemPipeline.Sample`) is the reference for wiring the library. To run it outside Docker: `docker compose up -d postgres`, then
`dotnet run --project src/IdemPipeline.Sample` (listens on `http://localhost:5080`).


## Creating an API key

Outside Development the API only accepts `X-Api-Key`. The configuration stores the **SHA-256 hash** of the key, never
the key itself. The hash is the lowercase hex of the SHA-256 of the key's UTF-8 bytes.

1. Generate a random key (32 random bytes as hex is 256 bits) and keep it secret:

   ```bash
   RAW_KEY=$(openssl rand -hex 32)
   ```

   ```powershell
   $bytes = New-Object byte[] 32
   [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
   $RawKey = ($bytes | ForEach-Object { $_.ToString('x2') }) -join ''
   ```

2. Hash it:

   ```bash
   printf '%s' "$RAW_KEY" | sha256sum | cut -d' ' -f1
   ```

   ```powershell
   $sha = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($RawKey))
   ($sha | ForEach-Object { $_.ToString('x2') }) -join ''
   ```

3. Add an entry with the **hash**, as environment variables (a double underscore is the section separator; see
   [.env.example](.env.example)) or under `Security:ApiKeys` in configuration:

   ```bash
   Security__ApiKeys__0__KeyId=acme-prod-1
   Security__ApiKeys__0__KeyHash=<the 64-character hex from step 2>
   Security__ApiKeys__0__TenantId=acme
   Security__ApiKeys__0__Role=tenant        # or "admin" for operator endpoints
   ```

4. Give the raw key to the client, which sends it as `X-Api-Key: <raw key>`. The tenant is then taken from the
   key's `TenantId`. To rotate, add a second entry, move clients over, then remove the old one (see
   [docs/SECURITY.md](docs/SECURITY.md)).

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
  "not exists". `INSERT` against a unique index on `(TenantId, Key)` lets PostgreSQL pick one winner. The database is the only
  coordination point; no external lock or cache is involved.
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
  `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Counters cover requests, duplicates, conflicts, dispatches, dead letters and
  replays; a histogram records outbox lag; `idempipeline.outbox.stuck` is a **gauge** holding the number of outbox rows
  currently stuck in `Processing`, replaced (not incremented) on every reconciliation check.
- Prometheus endpoint at `/metrics` mirroring the main counters (`idempipeline_idempotency_duplicates_total`,
  `idempipeline_outbox_dispatched_total`, and others) plus the gauge `idempipeline_outbox_stuck`. The mirrors are unlabelled.
- The `/metrics` counters are per process and start at 0 on every start: they are exported by the process that runs the dispatcher
  (`StartPrometheusBridge()` must be called in `Program.cs`, before `MapMetrics`). A freshly restarted container, or a scrape of a
  different replica than the one that dispatched, reads `idempipeline_outbox_dispatched_total 0` even though rows are `Dispatched`
  in the database. `idempipeline_outbox_dispatched_total` increments after the publisher returns and the lease-fenced status write
  succeeds, so it can lag a published message by a moment. Use `rate()`/`increase()` in Prometheus, not absolute values.
- `/health/live` and `/health/ready` return JSON; readiness checks Postgres and outbox lag
  (`Degraded` above 10, `Unhealthy` above 100 rows unpublished for more than 5 minutes). Check bodies never contain
  exception text.
- Background services: outbox dispatcher, outbox reconciliation, and retention pruning, each configured under its
  own options section in `appsettings.json`.

## Testing

**108 tests** (77 original behavior tests, 27 consumer-API tests, plus 4 for publisher/inbox safety and the dispatched metric). The suite is made of integration and chaos tests that run against real PostgreSQL in Testcontainers (no database fakes). There are no unit or property tests yet, and time-dependent waits use real clocks and polling. Run it with `dotnet test`; CI runs it on pushes and pull requests to `main`. Categories:

- Idempotency: concurrent duplicates, key reuse, missing headers, uncertain outcomes, refunds
- Outbox dispatcher: lease claim, retries, dead-lettering, lease-token fencing
- Inbox and ordering: consumer dedupe, quarantine of gaps and stale events, notification consumer
- DLQ: listing and replay without double apply
- Security: API-key auth, tenant isolation, rate limiting, input validation, audit log, startup guards
- Health and pruning
- Library consumer API: option validation at startup, production guards, `ApplyIdemPipeline`, `UseIdempotency<TDbContext>`, `IOutboxWriter`, custom `ITenantProvider` and `IEventPublisher` (including `AddIdemPipelinePublisher<T>()` running inbox consumers), the dispatched metric, admin endpoint policy
- Chaos (simulated failures, not real process kills): rollback mid-transaction, 10 parallel identical requests, a dispatcher restart that picks up an orphaned expired-lease row,
  out-of-order delivery, replay, lock timeout

`scripts/loadtest.js` is a [k6](https://k6.io) script with a steady-load scenario and a same-key storm scenario
(one `201`, nine `200` or `409`). With the API running: `k6 run scripts/loadtest.js`. See
[scripts/README.md](scripts/README.md).

## Prior art / Related packages

**[IdempotentAPI](https://www.nuget.org/profiles/ikyriakidis)** (by Ioannis Kyriakidis; roughly 700k downloads reported on
its NuGet profile) is the established .NET library for HTTP-level idempotency. It uses ASP.NET Core filters, stores
responses in a distributed cache (Redis, FusionCache) and guards concurrent duplicates with distributed locks (RedLock,
Madelson). If you only need "replay the same HTTP response for a repeated request", it does that well, and it is the
right choice when you already run Redis.

It covers the HTTP layer. It does not provide a transactional outbox, a leased dispatcher, consumer inbox dedupe,
per-aggregate ordering, dead-letter replay, an uncertain-outcome state, or pipeline-wide observability.

IdemPipeline targets the other half: **the whole exactly-once-effects pipeline**, inside one PostgreSQL database. Its
concurrency primitive is a **unique index** (`(TenantId, Key)` for requests, `(ConsumerName, MessageId)` for the inbox),
not a distributed lock or cache, so the idempotency key, the business row and the outbox row commit in a single
transaction. There is no Redis or lock service to run, and no window where the cache says "done" but the database
disagrees. The trade-off: it needs PostgreSQL and EF Core, and it does not cache arbitrary responses.

The two are **complementary, not competing**: IdempotentAPI answers "did I already see this HTTP request?";
IdemPipeline answers "was this business effect applied once, and did its event reach every consumer once, in order?".
Figures and package details above come from each project's public pages at the time of writing; verify them against the
current NuGet listings.

Other outbox/inbox libraries exist for .NET (for example MassTransit's transactional outbox and DotNetCore.CAP). They are
generally embedded alongside a message broker; IdemPipeline ships no broker adapter.
[docs/COMPARISON.md](docs/COMPARISON.md) compares them based on public documentation; verify before relying on it.
## License

MIT. See [LICENSE](LICENSE).
