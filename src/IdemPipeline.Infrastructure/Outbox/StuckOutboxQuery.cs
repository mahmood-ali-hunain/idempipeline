using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.Persistence;

namespace IdemPipeline.Infrastructure.Outbox;

/// <summary>
/// Finds outbox rows stuck in Processing. Shared by the reconciliation service and GET /api/outbox/stuck.
///
/// OutboxMessage has no "processing started" column. While a row is Processing, its
/// <see cref="OutboxMessage.NextAttemptAt"/> holds the lease expiry, set at claim time to
/// claimedAt + ProcessingLeaseSeconds (<see cref="OutboxMessage.MarkProcessing"/>). So
/// "claimed before now − StuckMultiplier × lease" is "NextAttemptAt before now − (StuckMultiplier − 1) × lease".
/// That holds as long as ProcessingLeaseSeconds hasn't changed since the claim.
/// </summary>
public static class StuckOutboxQuery
{
    public static TimeSpan Lease(OutboxDispatcherOptions dispatcher) =>
        TimeSpan.FromSeconds(dispatcher.ProcessingLeaseSeconds);

    /// <summary>now − StuckMultiplier × ProcessingLeaseSeconds: rows claimed before this are stuck.</summary>
    public static DateTimeOffset StuckThreshold(
        DateTimeOffset now, OutboxReconciliationOptions reconciliation, OutboxDispatcherOptions dispatcher) =>
        now - (reconciliation.StuckMultiplier * Lease(dispatcher));

    /// <summary>When a Processing row was claimed, derived from its lease expiry.</summary>
    public static DateTimeOffset? ClaimedAt(DateTimeOffset? nextAttemptAt, OutboxDispatcherOptions dispatcher) =>
        nextAttemptAt - Lease(dispatcher);

    public static IQueryable<OutboxMessage> Stuck(
        IdemPipelineDbContext db,
        DateTimeOffset now,
        OutboxReconciliationOptions reconciliation,
        OutboxDispatcherOptions dispatcher)
    {
        var leaseExpiredBefore = StuckThreshold(now, reconciliation, dispatcher) + Lease(dispatcher);
        return db.OutboxMessages.Where(m =>
            m.Status == OutboxStatus.Processing && m.NextAttemptAt != null && m.NextAttemptAt < leaseExpiredBefore);
    }
}
