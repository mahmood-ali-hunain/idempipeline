# Customization

## Tenant resolution: `ITenantProvider`

```csharp
public interface ITenantProvider { string? GetTenantId(HttpContext context); }
```

The default `ClaimsTenantProvider` reads the `tenant_id` claim. If it is missing **and**
`SecurityOptions.AllowHeaderTenantFallback` is on (Development/Testing only; Production refuses to start with it) it
reads `X-Tenant-Id` for an authenticated principal. Otherwise it returns `null`.

Register your own (after `AddIdemPipeline`) to take the tenant from anywhere else:

```csharp
builder.Services.Replace(ServiceDescriptor.Singleton<ITenantProvider, SubdomainTenantProvider>());
```

The middleware answers `401` when no tenant is resolved, `400` when it is longer than 128 characters, and `403` when an
`X-Tenant-Id` header is present and differs from the resolved tenant.

## Publishing: `IEventPublisher`

`AddIdemPipelineOutbox` registers a publisher that only logs. Register your transport (broker, HTTP call) as a scoped
`IEventPublisher`; the dispatcher calls it for every claimed message, at least once. Make the receiver idempotent on the
message id.

`AddIdemPipelineInbox` **replaces** the publisher with `InboxAwareEventPublisher`, which delivers to in-process consumers.
Call it before registering a custom publisher you want to win, or have your publisher call the inbox publisher.

## In-process consumers: `IInboxConsumer`

```csharp
public sealed class ShipmentConsumer(AppDbContext db) : IInboxConsumer
{
    public string ConsumerName => "shipment";           // part of the dedupe key: never rename
    public Task HandleAsync(OutboxMessage message, CancellationToken ct) { /* write via db; no external calls */ }
}
builder.Services.AddScoped<IInboxConsumer, ShipmentConsumer>();
```

`HandleAsync` runs inside the inbox transaction: effects written through the scoped context commit with the inbox row and
the sequence advance, or not at all. Events must carry per-aggregate sequence numbers 1, 2, 3 ...; a gap or a stale
number is quarantined in the DLQ, never applied.

## Admin endpoints and policies

```csharp
app.MapIdemPipelineAdminEndpoints(o =>
{
    o.RequireAuthorizationPolicy = "Admin";        // replay, outbox stuck, audit
    o.TenantAuthorizationPolicy  = "Tenant";       // DLQ list, uncertain-key resolve
    o.IncludeAuditEndpoint = false;                // drop what you do not want
    o.UseRateLimiting = false;                     // if you do not call AddIdemPipelineRateLimiting
});
```

These endpoints are never anonymous. The policies must exist: `AddIdemPipelineSecurity` registers `Admin` and `Tenant`;
with your own authentication, register policies with those names or point the options at yours.

## Uncertain outcomes

Throw `UncertainOutcomeException` from an endpoint after an external call whose result you cannot know. The middleware
discards the local rows, commits the key as `Uncertain`, answers `500`, and blocks retries with `409` until an operator
calls `POST /api/idempotency/{key}/resolve` (`confirmed` or `not-applied`).
