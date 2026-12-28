using IdemPipeline.Api.Idempotency;
using IdemPipeline.Api.Security;
using IdemPipeline.Infrastructure.Outbox;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Api.Outbox;

/// <param name="NextAttemptAt">The actual column: for a Processing row, the lease expiry set at claim time.</param>
/// <param name="ClaimedAt">Derived: NextAttemptAt - ProcessingLeaseSeconds (there is no processing-start column).</param>
public sealed record StuckOutboxItem(
    Guid Id,
    string AggregateType,
    string AggregateId,
    long SequenceNumber,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? ClaimedAt,
    int Attempts);

public sealed record StuckOutboxResponse(int Count, IReadOnlyList<StuckOutboxItem> Items);

public static class OutboxEndpoints
{
    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    public static IEndpointRouteBuilder MapOutboxEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/outbox/stuck", ListStuckAsync).RequireAuthorization(AuthPolicies.Admin).RequireRateLimiting(RateLimitPolicies.Admin);
        return app;
    }

    /// <summary>
    /// Processing rows claimed more than StuckMultiplier x ProcessingLeaseSeconds ago, oldest first.
    /// X-Tenant-Id is required like on every read, BUT outbox rows don't carry a tenant column, so this
    /// returns stuck rows of ALL tenants. It's an operator view; don't expose it to tenants as-is.
    /// No payloads are returned. "count" is the total; "items" is capped by ?limit.
    /// </summary>
    private static async Task<IResult> ListStuckAsync(
        HttpRequest httpRequest,
        IdemPipelineDbContext db,
        TimeProvider clock,
        IOptions<OutboxReconciliationOptions> reconciliationOptions,
        IOptions<OutboxDispatcherOptions> dispatcherOptions,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        if (!TenantContext.TryRead(httpRequest, out _, out var problem)
            || !TenantContext.TryReadLimit(limit, DefaultListLimit, MaxListLimit, out var take, out problem))
        {
            return problem!;
        }

        var dispatcher = dispatcherOptions.Value;
        var stuck = StuckOutboxQuery.Stuck(db, clock.GetUtcNow(), reconciliationOptions.Value, dispatcher).AsNoTracking();

        var count = await stuck.CountAsync(cancellationToken);
        var rows = await stuck
            .OrderBy(m => m.NextAttemptAt)
            .Take(take)
            .Select(m => new { m.Id, m.AggregateType, m.AggregateId, m.SequenceNumber, m.NextAttemptAt, m.Attempts })
            .ToListAsync(cancellationToken);

        var items = rows
            .Select(m => new StuckOutboxItem(
                m.Id, m.AggregateType, m.AggregateId, m.SequenceNumber, m.NextAttemptAt,
                StuckOutboxQuery.ClaimedAt(m.NextAttemptAt, dispatcher), m.Attempts))
            .ToList();

        return TypedResults.Ok(new StuckOutboxResponse(count, items));
    }
}
