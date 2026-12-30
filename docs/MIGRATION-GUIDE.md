# Migration guide: adding IdemPipeline to an existing app

1. **Pick one DbContext** that owns the idempotent writes. The key row, your business rows and the outbox row must share it.
2. **Install and register** as in [Getting started](GETTING-STARTED.md) (`ApplyIdemPipeline`, `AddIdemPipeline<TDbContext>`,
   `UseIdempotency<TDbContext>`).
3. **Generate a migration** and review it (compare with [the reference](migrations/reference-initial-idempipeline.cs)). It adds
   six tables and only their unique indexes; it does not touch your tables. On a large production database, apply it in a
   maintenance window or ensure `CREATE INDEX` on the new, empty tables is acceptable (it is: they start empty).
4. **Roll out the middleware first, in front of read-only traffic.** It only guards `POST`/`PATCH` on matched endpoints, so
   existing `GET`s are unaffected. Clients that do not send `Idempotency-Key` get `400` on writes: add the header to
   clients (or keep old routes off the middleware until they do).
5. **Tenant:** make sure every write has a tenant (claim, or your own `ITenantProvider`). Single-tenant app? Return a
   constant from a custom provider.
6. **Move event publishing to the outbox.** Replace "save, then publish" with `IOutboxWriter.WriteAsync` + one
   `SaveChangesAsync`. Register your transport with `AddIdemPipelinePublisher<T>()` (not a plain `IEventPublisher`, which would bypass the inbox; see [CUSTOMIZATION](CUSTOMIZATION.md)). Keep the old publish path running until the outbox
   drains, then remove it.
7. **Sequence numbers.** Per aggregate, start at 1 and increase by one. If you already have events in flight, start the
   new stream at 1 for new aggregates only; the inbox applies strictly `last + 1`.
8. **Operations:** wire `/health/ready`, scrape `/metrics`, alert on `idempipeline_outbox_stuck` and on DLQ rows, and set the
   admin policy before exposing `MapIdemPipelineAdminEndpoints`.
9. **Production checks:** call `StartupGuards.Validate(...)` (pass your own "never in production" config keys) so unsafe
   settings stop the host from starting.

Not covered: exactly-once *delivery* to external systems (they must honor an idempotency key), and non-PostgreSQL databases.
