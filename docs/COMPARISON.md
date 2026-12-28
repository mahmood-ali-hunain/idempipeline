# IdemPipeline compared to other idempotency / outbox solutions

IdemPipeline compared to other .NET idempotency and outbox solutions, plus a PHP library with a similar name. The projects solve overlapping but different problems. Most are **libraries** embedded in
a service, usually alongside a message broker. IdemPipeline is a **runnable reference service**
that wires the whole duplicate-handling pipeline together on one PostgreSQL database. The table records
what each project's public documentation describes at the time of writing. It is not a ranking, and a library that leaves a feature out may do so on
purpose. Entries marked "Not documented" may exist but were not found in the docs reviewed; verify against the current documentation.

## Feature table

Legend: **Yes** = built in · **Partial** = present with a narrower scope (see notes) · **No** = not provided ·
**Not documented** = not found in the project's own docs when this was written; check before relying on it.

| Project | Stack | Type | Outbox | Inbox dedupe | Ordering | DLQ | Replay | Lease takeover | Observability |
|---|---|---|---|---|---|---|---|---|---|
| **IdemPipeline** (this project) | .NET 10, PostgreSQL | Service | Yes [1] | Yes | Yes, per aggregate, with quarantine | Yes (table) | Yes, atomic, through the normal path | Yes | Yes (OpenTelemetry metrics + traces, health checks) |
| [MassTransit](https://masstransit.io) transactional outbox | .NET | Library | Yes | Yes [2] | Partial: key partitioning, no sequence checks [8] | Via the transport [3] | Via transport tooling [3] | Not documented | Yes (OpenTelemetry) |
| [DotNetCore.CAP](https://github.com/dotnetcore/CAP) | .NET | Library | Yes | Partial [4] | Not documented | Partial [5] | Partial, from the dashboard [5] | Not documented | Yes (dashboard, OpenTelemetry package) |
| [radynsade/idemflow](https://github.com/radynsade/idemflow) | PHP 8.4+, Doctrine DBAL | Library | No | No | No | No | Stored-result reuse only [6] | No [6] | Lifecycle events [6] |
| [EricksonLopez.Outbox](https://www.nuget.org/packages/EricksonLopez.Outbox) | .NET 8/9/10 | Library | Yes | Yes, separate package [7] | Not documented | Yes [7] | Not documented | Yes, stale lease recovery [7] | Not documented |

### Notes

1. IdemPipeline's dispatcher publishes to **in-process** consumers through `IEventPublisher`. It ships no broker
   adapter (RabbitMQ, Kafka, etc.). Making it publish to a real broker means writing an `IEventPublisher`.
2. MassTransit's transactional outbox (Entity Framework Core and MongoDB) includes an inbox that records received
   messages, so a consumer doesn't process the same message twice.
3. MassTransit needs a transport: RabbitMQ, Azure Service Bus, Amazon SQS and others, or its SQL database
   transport. Faulted messages move to the transport's error queue, and redelivery goes through the transport's
   tools. There's no replay that re-enters an idempotency check of its own.
4. CAP stores received messages and retries failed ones, but its docs say consumers must make themselves
   idempotent. Storing a received message isn't a dedupe guarantee.
5. Messages that run out of retries are marked failed in CAP's storage, and the dashboard can re-run them. There's
   no separate DLQ, and the re-run isn't guarded by an inbox check.
6. radynsade/idemflow covers the single-operation core: a stable identity per operation, detection of a key
   reused with different input, an atomic executor, and stored results. Its README doesn't describe leases,
   takeover, an outbox, an inbox or a DLQ. It publishes lifecycle events, not metrics or traces.
7. Per its NuGet page: an outbox in the same transaction as the business entities, exponential-backoff retries,
   dead-letter isolation and stale lease recovery. The inbox (`ON CONFLICT DO NOTHING` dedupe) is the companion
   package `EricksonLopez.Inbox`. Storage packages cover PostgreSQL, SQL Server, MySQL/MariaDB, Oracle, SQLite,
   MongoDB and EF Core. Broker packages cover RabbitMQ, Kafka, Azure Service Bus and Event Hubs, AWS SQS,
   Google Pub/Sub, NATS and Redis Streams.

8. MassTransit can partition message consumption by a key so that messages with the same key are handled in order by one
   consumer. That limits concurrency per key. It is not the same as checking a per-aggregate sequence number and
   quarantining a gap.

## Conclusion

**What IdemPipeline does that the others don't, as listed above:** it combines the whole pipeline in one runnable
service. That pipeline is request idempotency with an explicit `Uncertain` outcome, a transactional outbox, a leased
dispatcher, inbox dedupe, **per-aggregate ordering with quarantine**, a DLQ, **atomic replay that re-enters the same
idempotency path**, reconciliation of stuck rows and retention pruning, with tests aimed at each guarantee. Per-aggregate
ordering and replay-through-the-front-door are the two pieces not found in the documentation of the libraries listed.

**What the others do that IdemPipeline doesn't:** the .NET libraries integrate with real **message brokers**
(RabbitMQ, Kafka, Azure Service Bus, SQS and more) and with **several databases**. MassTransit and CAP also document
retry, scheduling and saga or dashboard tooling that IdemPipeline does not have. IdemPipeline covers one PostgreSQL
database, has no broker adapter, and its effects are exactly-once only within that database. It doesn't attempt
distributed transactions across several databases or services. For a production
system on a broker, one of the libraries is the natural starting point. IdemPipeline is better read as a worked
example of how the pieces fit, and of the invariants each one has to keep.

*Compiled from each project's public documentation in December 2026. Projects change; check the linked docs before deciding.*
