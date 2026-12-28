# IdemPipeline design

This document walks through the five core pieces of IdemPipeline. For each one it covers:

1. **What it is**
2. **The failure it prevents**
3. **Why the naive approach fails**, with a concrete timeline
4. **The mechanism**: the exact table, index and transaction boundary that make it work

> Table and column names in the sketches below are illustrative; the "Implementation" subsections give the exact
> names. The *shape* (which columns are unique, what shares a transaction) is the part that must not change.

**Architecture diagram:** see [README.md → Architecture](../README.md#architecture) (Mermaid). It shows the
request transaction, the leased dispatcher, the inbox / sequence / quarantine path, DLQ replay back to the
original outbox row, health checks, the reconciliation and pruning services, and the OpenTelemetry signals.
One diagram is kept in the README so the two copies can't drift apart.

---

## 0. Ground rules

**What we guarantee:**

> Every event committed to the outbox is published **at least once**, and every accepted
> request or message has its business effect on IdemPipeline's database applied **exactly once**.

We do **not** claim exactly-once *delivery*. When a sender gets no acknowledgement, it can't
tell whether the message or the ack was lost, so it must either retry (risking a duplicate)
or give up (risking a loss). Every reliable system picks "retry". That means duplicates are
normal, and our job is to make them harmless.

**The one tool we lean on:** PostgreSQL transactions plus unique indexes. Every piece below
reduces to "write a row whose uniqueness is enforced by the database, in the same transaction
as the effect". No external lock or cache is involved in correctness.

**Why `INSERT ... ON CONFLICT DO NOTHING` and not "catch the duplicate-key exception":**
in PostgreSQL, an error inside a transaction aborts the whole transaction, and every later
statement fails until rollback. Catching `23505 unique_violation` would need a savepoint
around every insert. `ON CONFLICT DO NOTHING` reports "0 rows inserted" without aborting
anything, so it's simpler and cheaper. EF Core's `SaveChanges` can't express this, so these
specific inserts are done with raw SQL through the same `DbContext` connection and
transaction.

*Exception:* the idempotency middleware inserts the key row with
`SaveChanges` and catches `23505`. That's safe there only because the key insert is the
**first** statement of its transaction. Nothing else has been written yet, so aborting the
transaction and rolling it back loses nothing. Any insert that comes *after* other writes in
the same transaction (inbox, quarantine) must use `ON CONFLICT DO NOTHING`.

---

## 1. Idempotency key

### What it is

Every `POST` / `PATCH` carries two headers:

```
Idempotency-Key: 7f3c9a2e-...      (client-generated, unique per logical operation)
X-Tenant-Id:     acme
```

The key names the *intent* ("charge order 42"), not the HTTP attempt. Every retry of the same
intent reuses the same key. IdemPipeline stores the key, a fingerprint of the request, and the
final response. A later request with the same key gets the stored response back instead of
running the logic again.

### Failure it prevents

Duplicate side effects from client retries, proxy retries, webhook redelivery and
double-clicks, including the hardest case: **duplicates arriving at the same instant**.

### Why the naive approach fails

Naive approach: **check-then-act**.

```csharp
if (!await db.Keys.AnyAsync(k => k.Key == key))    // check
{
    ChargeCard();                                   // act
    db.Keys.Add(new Key(key)); await db.SaveChangesAsync();
}
```

Two identical requests, A and B, arrive 1 ms apart:

```
time   Request A                       Request B
t0     SELECT key → not found
t1                                     SELECT key → not found
t2     charge card $50
t3                                     charge card $50          ← double charge
t4     INSERT key → ok
t5                                     INSERT key → dup / or no unique idx: ok
```

Both requests passed the check before either one wrote. A transaction alone doesn't fix
this: under `READ COMMITTED` (Postgres's default), A's uncommitted row is invisible to B's
`SELECT`. `SERIALIZABLE` would catch it, but by aborting one transaction with a
serialization error that every caller has to retry, and only if *every* code path uses it.

Naive approach #2: **a Redis lock** (`SET key NX PX 30000`). This fails in quieter ways:

- The lock expires while A is still working (a GC pause, a slow DB), so B takes it and runs too.
- Redis fails over to a replica that never received the lock (replication is async).
- The lock isn't part of the DB transaction. A can commit the charge and then crash before
  recording that the key was used.

### The mechanism

**Table `idempotency_keys`:**

| Column | Type | Notes |
|---|---|---|
| `tenant_id` | text | part of PK |
| `key` | text | part of PK, max length enforced (e.g. 255) |
| `request_hash` | bytea | SHA-256 of method + route + canonical body |
| `status` | text/enum | `Completed` (rows only become visible once committed) |
| `response_status` | int | stored HTTP status |
| `response_body` | bytea/jsonb | stored HTTP body |
| `response_headers` | jsonb | the replay-safe subset (e.g. `Location`) |
| `created_at` | timestamptz | |
| `expires_at` | timestamptz | retention window, e.g. 24h, after which a cleanup job deletes the row |

**Index:** `PRIMARY KEY (tenant_id, key)`. **This is the concurrency primitive.**

**Transaction boundary:** the idempotency row, the business effect, the outbox row and the
stored response are all written in **one** transaction:

```sql
BEGIN;                                   -- READ COMMITTED, with SET LOCAL lock_timeout = '5s'

INSERT INTO idempotency_keys (tenant_id, key, request_hash, status, created_at, expires_at)
VALUES ($tenant, $key, $hash, 'Completed', now(), now() + interval '24 hours')
ON CONFLICT (tenant_id, key) DO NOTHING;          -- 1 row → we own it; 0 rows → duplicate

-- if 1 row inserted:
--   apply the business effect (e.g. INSERT payment, UPDATE account; version += 1)
--   INSERT INTO outbox_messages (...)                       -- see §3
--   UPDATE idempotency_keys SET response_status = ..., response_body = ...
--     WHERE tenant_id = $tenant AND key = $key;
COMMIT;
```

Why this works, including under 10 simultaneous duplicates:

- When A has inserted `(acme, pay-42)` but not yet committed, B's `INSERT` for the same key
  **blocks on the unique index** until A finishes. PostgreSQL does this itself. No lock
  code on our side.
- If A **commits**, B's `INSERT ... ON CONFLICT DO NOTHING` returns 0 rows. B then reads the
  committed row and replays A's stored response.
- If A **rolls back** (crash, exception), its row vanishes and B's `INSERT` succeeds, so B
  does the work instead. Nothing is half-done, because the effect was in A's rolled-back
  transaction too.
- If A is slow, B gives up after `lock_timeout` and returns `409 Conflict` with
  `Retry-After`. The client retries later with the same key.

Because the key row and the effect share one commit, there is **no crash window** where the
effect happened but the key wasn't recorded, or the reverse.

**HTTP behaviour:**

| Situation | Response |
|---|---|
| Missing `Idempotency-Key` or `X-Tenant-Id` on POST/PATCH | `400 Bad Request` |
| First request with this key | Process normally, store and return the response |
| Same key, same `request_hash`, already completed | Stored response, plus header `Idempotency-Replayed: true` |
| Same key, first request still in flight | Wait (bounded by `lock_timeout`), then replay; on timeout `409` + `Retry-After` |
| Same key, **different** `request_hash` | `422 Unprocessable Entity`: key reuse with a different payload is a client bug |

### Implementation

The implementation lives in `src/IdemPipeline.Api/Idempotency/IdempotencyMiddleware.cs`, and
the schema in the `InitialCreate` migration. It differs from the sketch above in these ways:

- **Schema:** the table is `IdempotencyKeys`, with a surrogate `Id` (uuid v7) primary key and
  a **unique index** `IX_IdempotencyKeys_TenantId_Key` on `(TenantId, Key)`. The index is
  what does the concurrency work. `Status` is `InProgress` or `Completed`. `ResponseJson` is
  `jsonb`, and the response status code isn't stored yet.
- **Flow:**
  1. Validate the headers (`400` problem+json if missing, or over 64/255 chars).
  2. Hash method + path + body with SHA-256. The body is buffered and rewound.
  3. *Fast path (read-only):* look up the key. Completed with the same hash → `200` + the
     cached body + `Idempotency-Replayed: true`. Different hash → `422`. `InProgress` → `409`.
     The lookup never grants ownership, so it's not a check-then-act. Only the insert does
     that.
  4. *Slow path:* `BeginTransaction` → `set_config('lock_timeout', '<n>ms', true)` (the
     bindable form of `SET LOCAL`, `n` from `Idempotency:LockTimeoutSeconds`, default 5) →
     insert the key row (`InProgress`) → `SaveChanges`. On `23505` (the winner committed) or
     `55P03` (the winner is still running past `lock_timeout`) → roll back → `409` +
     `Retry-After: 1`.
  5. Run the endpoint with `Response.Body` swapped for a buffer. The endpoint writes `Charge` +
     `OutboxMessage` through the **same scoped `DbContext`**, so they join the open transaction.
  6. 2xx → mark the key `Completed` with the buffered body → **commit** → only then copy the
     buffer to the client. Non-2xx or exception → roll back (the key becomes retryable) and
     pass the response or exception through.
- **What a concurrent duplicate sees:** the winner's uncommitted row is invisible under
  `READ COMMITTED`, so a duplicate skips the fast path and **blocks on the unique index**.
  When the winner commits it gets `23505` → `409`. When the winner rolls back, its own
  insert succeeds and it does the work. Duplicates that arrive after the commit get a `200`
  replay. In practice the `InProgress` fast-path branch can't fire while everything happens
  in one transaction. It's kept as a defensive guard.
- **Limitation:** the original status code is not stored, so replays are always `200`.
- **jsonb normalizes JSON:** a replayed body is semantically the same as the original, but
  key order and whitespace can differ.

**Rule:** the business handler must never make an external call (payment provider, email)
inside this transaction. External calls go through the outbox (§3), and they carry our
idempotency key downstream where the provider supports it.

---

## 2. Transactional inbox

### What it is

A table on the **consumer** side that records every message the consumer has processed,
keyed by `(consumer_name, message_id)`. Before doing any work, the consumer tries to insert
its inbox row. If the row already exists, the message is a duplicate and is skipped.

### Failure it prevents

Double-processing when the transport redelivers a message. Redelivery happens when the ack
is lost, when the consumer crashes after doing the work but before acking, when a
visibility timeout expires, and also, on purpose, when the outbox re-publishes (§3).

### Why the naive approach fails

Naive approach #1: **do the work, then mark it done, in separate steps.**

```
t0   receive message M1 (debit account $50)
t1   UPDATE accounts SET balance = balance - 50      -- committed
t2   ── process crashes ──
t3   broker redelivers M1 (it was never acked)
t4   "processed" table has no M1 → debit again       ← $100 debited
```

Naive approach #2: **an in-memory "seen" set.** It's empty after every restart, and it isn't
shared between two consumer instances, so instance 2 happily processes what instance 1
already did.

### The mechanism

**Table `inbox_messages`:**

| Column | Type | Notes |
|---|---|---|
| `consumer_name` | text | part of PK, e.g. `ledger-projector` |
| `message_id` | uuid | part of PK, the outbox row's id, stable across redeliveries |
| `received_at` | timestamptz | |
| `processed_at` | timestamptz | |

**Index:** `PRIMARY KEY (consumer_name, message_id)`.

`consumer_name` is part of the key because one message legitimately has several consumers
(the ledger and the email notifier each process `PaymentCaptured` once).

**Transaction boundary:**

```sql
BEGIN;
INSERT INTO inbox_messages (consumer_name, message_id, received_at, processed_at)
VALUES ($consumer, $messageId, now(), now())
ON CONFLICT (consumer_name, message_id) DO NOTHING;   -- 0 rows → duplicate: COMMIT, ack, stop

-- ordering check (§4), then apply the effect
COMMIT;
-- only now: ack the message to the transport
```

Crash analysis:

- Crash **before COMMIT**: nothing persisted. The redelivery processes it fresh. Correct.
- Crash **after COMMIT, before ack**: the redelivery hits the inbox row and is skipped. Correct.

Retention: inbox rows must live at least as long as the transport might redeliver (plus
replay windows, §5). Start with 30 days and prune with a cleanup job.

---

## 3. Transactional outbox

### What it is

An `outbox_messages` table in the **same database** as the business data. Instead of
publishing an event directly, the request handler inserts an outbox row in the same
transaction as the business change. A `BackgroundService` (the dispatcher) later reads
unpublished rows, publishes them through a publisher abstraction, and marks them published.

### Failure it prevents

The **dual-write problem**: the database and the message transport are two systems, and no
transaction spans both. Without an outbox, a crash leaves them disagreeing.

### Why the naive approach fails

Naive approach #1: **save, then publish.**

```
t0   BEGIN; INSERT payment; COMMIT;     -- payment exists
t1   ── crash ──
t2   publish PaymentCaptured            -- never happens
     → the ledger never hears about the payment; the event is lost forever
```

Naive approach #2: **publish, then save.**

```
t0   publish PaymentCaptured            -- downstream reacts
t1   BEGIN; INSERT payment; → constraint violation → ROLLBACK
     → a "ghost" event for a payment that doesn't exist
```

Neither order is safe, and retrying doesn't help. You can't retry a step you don't know
failed.

### The mechanism

**Table `outbox_messages`:**

| Column | Type | Notes |
|---|---|---|
| `id` | uuid | PK; becomes the `MessageId` the inbox dedupes on |
| `tenant_id` | text | |
| `aggregate_type` | text | e.g. `Order` |
| `aggregate_id` | text | e.g. `order-42` |
| `sequence` | bigint | the aggregate's version after this change (§4) |
| `event_type` | text | e.g. `OrderPaid` |
| `payload` | jsonb | |
| `headers` | jsonb | trace context (`traceparent`), idempotency key, correlation id |
| `created_at` | timestamptz | |
| `published_at` | timestamptz null | `NULL` = not yet published |
| `attempts` | int | publish attempts so far |
| `next_attempt_at` | timestamptz | for backoff |
| `last_error` | text null | |

**Indexes:**

- `PRIMARY KEY (id)`
- `UNIQUE (aggregate_type, aggregate_id, sequence)`: two events can never claim the same
  slot in an aggregate's history.
- Partial index `(next_attempt_at) WHERE published_at IS NULL`: keeps the dispatcher's
  polling query cheap no matter how many published rows pile up.

**Transaction boundary (write side):** the outbox `INSERT` is part of the request
transaction shown in §1. The payment row and its event commit together or not at all.

**Dispatcher loop (separate, short transactions):**

```sql
BEGIN;
SELECT * FROM outbox_messages
WHERE published_at IS NULL AND next_attempt_at <= now()
ORDER BY created_at
LIMIT 100
FOR UPDATE SKIP LOCKED;          -- several dispatcher instances share work without blocking

-- publish each row
UPDATE outbox_messages SET published_at = now() WHERE id = ANY($published);
UPDATE outbox_messages SET attempts = attempts + 1,
       next_attempt_at = now() + backoff(attempts), last_error = $err
WHERE id = ANY($failed);
COMMIT;
```

Crash analysis: if the dispatcher crashes **after publishing but before** `published_at` is
committed, the row is published again on restart. **This is deliberate**: the outbox gives
at-least-once publishing, and the inbox (§2) turns that into exactly-once effects. The
outbox's job is "never lose", the inbox's job is "never double-apply".

`SKIP LOCKED` also means two dispatchers can publish events of the same aggregate out of
order. That's one reason per-aggregate ordering (§4) is enforced on the **consumer** side.

---

## 4. Per-aggregate ordering

### What it is

Every aggregate (an order, an account) has a version that goes up by exactly 1 on each
change, and every event carries it as `sequence`. Each consumer remembers the last sequence
it applied per aggregate. It applies an event only if `sequence = last_applied + 1`.
Anything else is **quarantined**.

### Failure it prevents

An older event being applied after a newer one, leaving the read model or downstream state
**permanently wrong** without any error.

### Why the naive approach fails

Naive approach #1: **apply in arrival order.**

```
producer emits:   #2 OrderPaid      #3 OrderCancelled
consumer gets:    #3 OrderCancelled (t0)   then   #2 OrderPaid (t1, delayed redelivery)
naive result:     status = Paid     ← a cancelled order shows as paid; refund never triggered
```

Naive approach #2: **compare timestamps ("last write wins").** Clocks on different machines
drift. Two events in the same millisecond tie. And "newest timestamp wins" still drops the
older event's *effect* silently when it arrives late. There's no record anything went wrong.

### The mechanism

**Producer side:** the aggregate row has a `version bigint` column, incremented in the same
transaction as the change and used as an optimistic-concurrency token (`UPDATE ... WHERE id =
$id AND version = $expected`). The new version is written into the outbox row's `sequence`.
`UNIQUE (aggregate_type, aggregate_id, sequence)` on the outbox backs it up.

**Consumer-side table `aggregate_checkpoints`:**

| Column | Type | Notes |
|---|---|---|
| `consumer_name` | text | part of PK |
| `aggregate_type` | text | part of PK |
| `aggregate_id` | text | part of PK |
| `last_applied_sequence` | bigint | |
| `updated_at` | timestamptz | |

**Index:** `PRIMARY KEY (consumer_name, aggregate_type, aggregate_id)`.

**Table `quarantined_events`:**

| Column | Type | Notes |
|---|---|---|
| `id` | bigserial | PK |
| `consumer_name`, `aggregate_type`, `aggregate_id` | text | |
| `sequence` | bigint | |
| `message_id` | uuid | |
| `payload`, `headers` | jsonb | the full message, so it can be released later |
| `reason` | text | `Gap` or `Stale` |
| `quarantined_at` | timestamptz | |
| `released_at` | timestamptz null | |

**Index:** `UNIQUE (consumer_name, message_id)`, so the same message is quarantined only once.

**Transaction boundary:** the same transaction as the inbox insert (§2):

```sql
BEGIN;
-- inbox insert (§2); stop if duplicate
SELECT last_applied_sequence FROM aggregate_checkpoints
WHERE consumer_name = $c AND aggregate_type = $t AND aggregate_id = $id
FOR UPDATE;                                   -- serializes consumers of the same aggregate
                                              -- (missing row = 0, inserted on first event)
```

| Incoming `sequence` | Decision |
|---|---|
| `= last + 1` | **Apply** the effect, set `last_applied_sequence = sequence`, then release any quarantined `last + 2, last + 3, ...` in order, in the same transaction |
| `> last + 1` | **Quarantine** with reason `Gap`; it's waiting for the missing events |
| `<= last` (with a new `MessageId`) | **Quarantine** with reason `Stale`; it should be impossible, so it needs a human |

```sql
COMMIT;   -- then ack
```

"Quarantined, never silently applied" also means **never silently dropped**. Each
quarantined event is a row you can query, alert on (a metric of quarantine count and age),
and release or discard deliberately. A gap that doesn't close within a threshold raises an
alert. It usually means an upstream event went to the DLQ (§5).

---

## 5. Dead-letter queue + safe replay

### What it is

When a message fails processing repeatedly, it's moved to a `dead_letters` table instead of
being retried forever. An operator can inspect it, fix the cause (a bug, bad data, a missing
reference), and **replay** it. The replay goes through the normal consumer path, inbox and
ordering checks included.

### Failure it prevents

- **Head-of-line blocking:** one poison message retried forever stalls everything behind it.
- **Silent data loss:** dropping a failing message loses its effect for good.
- **Double-apply on replay:** a careless replay re-runs an effect that already happened.

### Why the naive approach fails

Naive approach #1: **retry forever.** A message with a malformed payload fails
deterministically. Every retry fails, the partition or queue stops moving, and lag alarms go
off for an unrelated reason.

Naive approach #2: **drop after N tries.** The order is never fulfilled, and nobody knows.

Naive approach #3: **replay by calling the handler directly, or by re-publishing under a new
id.**

```
t0   M7 "debit $50" fails 5x on a transient-looking error → DLQ
     (actually: the debit committed on attempt 5, but the ack/response was lost,
      so the failure was recorded anyway)
t1   operator clicks "replay", which calls DebitHandler(M7.payload) directly
     → no inbox check → second debit                         ← $100 debited
t2   operator double-clicks "replay"                         ← $150 debited
```

### The mechanism

**Table `dead_letters`:**

| Column | Type | Notes |
|---|---|---|
| `id` | uuid | PK |
| `consumer_name` | text | |
| `message_id` | uuid | the **original** `MessageId`, kept as is |
| `payload`, `headers` | jsonb | the original message |
| `error_type`, `error_message`, `stack_trace` | text | from the last failure |
| `attempt_count` | int | |
| `first_failed_at`, `last_failed_at` | timestamptz | |
| `status` | text | `Pending`, `Replayed` or `Discarded` |
| `resolved_at` | timestamptz null | |

**Index:** `UNIQUE (consumer_name, message_id)`. A message is dead-lettered once per
consumer. A repeat failure after replay updates the existing row instead of adding a new one.

**Retry policy before the DLQ:**

- **Transient** errors (timeouts, connection resets, lock timeouts) are retried with
  exponential backoff plus jitter, up to N attempts.
- **Deterministic** errors (deserialization failure, schema or validation violation) go
  straight to the DLQ, because retrying can't fix them.
- A failed attempt **rolls back its whole transaction**, inbox row included, so a
  dead-lettered message has left no trace in the consumer's state.

**Replay:**

```
POST /admin/dead-letters/{id}/replay
Idempotency-Key: replay-<dead_letter_id>-<n>      ← the replay request itself is idempotent
X-Tenant-Id: ...
```

1. Load the dead letter and re-inject its **original** `MessageId`, payload and headers into
   the normal consumer entry point. Never call a handler directly.
2. The inbox insert (§2) runs as usual:
   - If the effect **never committed** (the normal case), the insert succeeds and the effect
     applies once.
   - If the effect **did commit** after all (the t0 case above), the insert hits the existing
     row, so it's a duplicate and is skipped. That's the safety net.
3. The ordering check (§4) runs as usual. If later events were quarantined waiting on this
   one (`Gap`), they are released in order in the same transaction.
4. Mark the dead letter `Replayed` in the same transaction as the consumer's commit.

Because the replay endpoint is itself behind an idempotency key, a double-clicked "Replay"
button produces one replay, not two. Replaying a replayed message is a no-op, not a second
effect.

---

## How the pieces cover each other

| Failure | Caught by |
|---|---|
| Client retries / double-click | Idempotency key (§1) |
| 10 concurrent identical requests | Unique index on `(tenant_id, key)` + PG blocking insert (§1) |
| Crash between DB write and publish | Outbox in the same transaction (§3) |
| Dispatcher publishes twice | Inbox (§2) |
| Transport redelivers | Inbox (§2) |
| Events arrive out of order | Sequence check + quarantine (§4) |
| Poison message | Retry policy + DLQ (§5) |
| Replay of something that half-worked | Replay through inbox, original `MessageId` (§5 → §2) |
| External effect of unknown outcome | `Uncertain` key status: retries get `409` until an operator resolves it (below) |
| Dispatcher dead, rows stuck in `Processing` | Reconciliation service + `GET /api/outbox/stuck` (below) |

## Operational additions

**Uncertain outcomes.** An endpoint that can't tell whether an external side effect happened throws
`UncertainOutcomeException`. The middleware rolls back to a savepoint taken right after the key insert, which
discards the endpoint's local rows (charge + outbox). It then marks the key `Uncertain`, commits that alone, and
answers `500`. Retries with the key get `409` until `POST /api/idempotency/{key}/resolve` runs with `confirmed`
(the key becomes `Completed`, with no stored body) or `not-applied` (the key is deleted and can be retried). The
resolve step is a single conditional `UPDATE`/`DELETE ... WHERE Status = 'Uncertain'`, and the resolve call goes
through the idempotency middleware like any POST. Local rows aren't committed with an uncertain key: a committed
charge plus "not-applied" plus a retry would collide with the Charges unique index, and the outbox would have
published an event for an operation nobody can vouch for.

**Reconciliation.** Every `CheckIntervalMinutes`, a read-only service counts `Processing` rows claimed more than
`StuckMultiplier × ProcessingLeaseSeconds` ago, then logs a warning and sets the `idempipeline.outbox.stuck` gauge (`idempipeline_outbox_stuck` on `/metrics`) to the current stuck count; the gauge is set to 0 when nothing is stuck. There's
no claim-time column: a Processing row's `NextAttemptAt` is its lease expiry (claim + lease), so the claim time
is derived from it.

**Pruning.** Every `RunIntervalHours`: Completed/Uncertain keys past `IdempotencyRetentionDays` (by `CompletedAt`),
inbox rows past `InboxRetentionDays`, and `Dispatched` outbox rows past `OutboxDispatchedRetentionDays`. An outbox row
an un-replayed dead letter still references is never pruned, because replay needs it. Each step is isolated, so a
failure is logged and the next step still runs.

## Observability

> The meter `IdemPipeline` exposes `idempipeline.idempotency.requests|duplicates|conflicts`,
> `idempipeline.outbox.dispatched|dead_lettered|stuck`, `idempipeline.dlq.replays` and the `idempipeline.outbox.lag`
> histogram. The list below is the broader set of signals worth tracking.

- `idempipeline.idempotency.replays`: duplicate requests answered from storage
- `idempipeline.idempotency.conflicts`: `409` / `422` responses
- `idempipeline.outbox.pending` and `idempipeline.outbox.lag_seconds`: age of the oldest unpublished row
- `idempipeline.inbox.duplicates_skipped`
- `idempipeline.ordering.quarantined` (by reason) and the oldest quarantine age
- `idempipeline.dlq.pending`

Traces propagate `traceparent` through outbox `headers`, so one request can be followed from
HTTP call → outbox → dispatcher → consumer, including the duplicates that got skipped.
