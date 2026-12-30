# Getting started

IdemPipeline needs ASP.NET Core, EF Core and **PostgreSQL** (it uses `INSERT ... ON CONFLICT`, `FOR UPDATE SKIP LOCKED`
and unique indexes). A complete host is in [src/IdemPipeline.Sample](../src/IdemPipeline.Sample).

## 1. Install

```bash
dotnet add package IdemPipeline --version 0.2.0
```


### Target frameworks

The package targets `net10.0` only. **TODO (net8.0):** a `net8.0` build restores (EF Core 8.x / Npgsql 8.x would need
per-framework package versions) but does not compile yet, because the code uses two .NET 9 APIs:
`Guid.CreateVersion7()` (outbox/key/inbox ids) and `Convert.ToHexStringLower`. Both need small polyfills first.

## 2. Add the tables to your DbContext

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyIdemPipeline();   // IdempotencyKeys, OutboxMessages, InboxMessages,
                                            // AggregateSequences, DeadLetterMessages, AuditLogs
        // your own entities here
    }
}
```

Do not enable a retrying execution strategy (`EnableRetryOnFailure`): it cannot wrap the user-initiated transaction the
middleware opens.

## 3. Register services

```csharp
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));

builder.Services.AddIdemPipeline<AppDbContext>(o => o.LockTimeoutSeconds = 5);
builder.Services.AddIdemPipelineOutbox(o => o.MaxAttempts = 5);   // leased dispatcher
builder.Services.AddIdemPipelineInbox();                          // inbox dedupe + ordering
builder.Services.AddIdemPipelineDlq();
builder.Services.AddIdemPipelineReconciliation();
builder.Services.AddIdemPipelinePruning();
builder.Services.AddIdemPipelineHealthChecks();                   // "postgres", "outbox_lag" (tag: ready)

// Optional wrappers (skip them if you bring your own auth / rate limiting):
builder.Services.AddIdemPipelineSecurity(o => builder.Configuration.GetSection("Security").Bind(o));
builder.Services.AddIdemPipelineRateLimiting();

builder.Services.AddScoped<IInboxConsumer, MyConsumer>();
// Your own transport (broker, HTTP)? Use AddIdemPipelinePublisher<MyTransport>() so the inbox still runs. See CUSTOMIZATION.md.
```

Every option is validated with data annotations and checked at startup: a bad value stops the host from starting.

## 4. Pipeline order

```csharp
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();      // if you use AddIdemPipelineRateLimiting
app.UseAuthorization();
app.UseIdempotency<AppDbContext>();   // after auth: it needs the tenant
app.MapIdemPipelineAdminEndpoints(o => o.RequireAuthorizationPolicy = "Admin");
```

`POST`/`PATCH` endpoints now require an `Idempotency-Key` header and an authenticated tenant.

> **Order matters.** Keep exactly: `UseAuthentication` -> `UseRateLimiter` -> `UseAuthorization` -> `UseIdempotency<TDbContext>`. If the rate limiter runs after authorization, requests that fail authentication are rejected before they reach it and so skip the limits entirely, which lets an attacker guess keys without being throttled. Idempotency goes last because it needs the authenticated tenant.

### Recommended Kestrel limits

The idempotency middleware buffers the request body in order to hash it, so cap what Kestrel will accept:

```csharp
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 32 * 1024;         // 32 KB: the body is buffered to be hashed
    k.Limits.MaxRequestHeadersTotalSize = 16 * 1024; // 16 KB
    k.Limits.MaxRequestLineSize = 8 * 1024;          // 8 KB
});
```

## 5. Write effect and event together

```csharp
app.MapPost("/api/orders", async (CreateOrder req, IdempotencyContext idem, AppDbContext db,
                                  IOutboxWriter outbox, CancellationToken ct) =>
{
    var order = new Order(idem.TenantId, req.Total);
    db.Orders.Add(order);
    await outbox.WriteAsync(new OutboxEvent("Order", order.Id.ToString(), 1, "OrderCreated", json), ct);
    await db.SaveChangesAsync(ct);                  // one transaction with the idempotency key
    return Results.Created($"/api/orders/{order.Id}", new { order.Id });
});
```

`IOutboxWriter.WriteAsync` adds the row to your `DbContext`; your `SaveChangesAsync` persists it inside the
middleware's transaction, so key, effect and outbox row commit or roll back together. `HttpContext.GetIdempotencyContext()`
returns the same `IdempotencyContext`.

## 6. Create the migration

The library ships **no migrations**; you own the schema.

```bash
dotnet ef migrations add AddIdemPipeline --project <your project>
dotnet ef database update
```

[docs/migrations/reference-initial-idempipeline.cs](migrations/reference-initial-idempipeline.cs) shows the tables and
unique indexes this produces, for review.

## 7. Verify

Send the same `POST` twice with one `Idempotency-Key`: the first returns `201`, the second `200` with
`Idempotency-Replayed: true`. See the README quick start for a `curl` example.
