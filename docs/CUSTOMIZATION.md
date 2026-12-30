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

`AddIdemPipelineOutbox` registers a publisher that only logs. The dispatcher calls the registered `IEventPublisher` for
every claimed message, at least once, so make the receiver idempotent on the message id.

`AddIdemPipelineInbox` makes `InboxAwareEventPublisher` **the** `IEventPublisher`: it is what runs inbox dedupe,
per-aggregate ordering and every `IInboxConsumer`.

> **Footgun: a plain registration bypasses the inbox.** If you use the inbox and then register your own
> `IEventPublisher` (`AddScoped<IEventPublisher, MyPublisher>()`), it replaces `InboxAwareEventPublisher`. Messages are
> marked `Dispatched` and your publisher runs, but **no `IInboxConsumer` ever executes** and nothing reports an error.

### Recommended: `AddIdemPipelinePublisher<T>()`

Write your transport as an ordinary `IEventPublisher` and register it with the helper. The library runs your
transport first, then `InboxAwareEventPublisher` (so consumers and dedupe still run):

```csharp
public sealed class BrokerPublisher(IBrokerClient broker) : IEventPublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken ct) =>
        broker.SendAsync(message.EventType, message.Payload, messageId: message.Id, ct);   // dedupe on message.Id downstream
}

builder.Services.AddIdemPipelineOutbox();
builder.Services.AddIdemPipelineInbox();
builder.Services.AddScoped<IInboxConsumer, ShipmentConsumer>();
builder.Services.AddIdemPipelinePublisher<BrokerPublisher>();   // order vs AddIdemPipelineInbox does not matter
```

If your transport throws, the inbox step is skipped and the dispatcher retries the message with backoff.

### Manual alternative: delegate to `InboxAwareEventPublisher`

If you want full control over the order (for example inbox first, transport after), inject the public
`InboxAwareEventPublisher` (registered by `AddIdemPipelineInbox`) and call it yourself:

```csharp
public sealed class MyPublisher(InboxAwareEventPublisher inbox, IBrokerClient broker) : IEventPublisher
{
    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        await broker.SendAsync(message.EventType, message.Payload, message.Id, ct);
        await inbox.PublishAsync(message, ct);   // without this line the inbox consumers never run
    }
}

builder.Services.AddScoped<IEventPublisher, MyPublisher>();   // after AddIdemPipelineInbox()
```

Not using the inbox at all (no `IInboxConsumer`)? Then a plain `AddScoped<IEventPublisher, MyPublisher>()` is correct.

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
