using IdemPipeline.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Outbox;

/// <summary>One event to put in the outbox.</summary>
/// <param name="AggregateType">Aggregate kind, e.g. "Charge". Part of the ordering key.</param>
/// <param name="AggregateId">Aggregate identity. Part of the ordering key.</param>
/// <param name="SequenceNumber">Per-aggregate version, starting at 1 and increasing by 1; consumers apply strictly in order.</param>
/// <param name="EventType">Event name, e.g. "ChargeCreated".</param>
/// <param name="PayloadJson">JSON payload (stored as jsonb). Never logged at Information.</param>
public sealed record OutboxEvent(string AggregateType, string AggregateId, long SequenceNumber, string EventType, string PayloadJson);

/// <summary>Writes outbox rows on the caller's DbContext, so they commit with the business effect.</summary>
public interface IOutboxWriter
{
    /// <summary>
    /// Adds the event to the current unit of work and returns the message id (the id consumers dedupe on).
    /// It does NOT save: the row is persisted by the caller's next <c>SaveChanges</c>, inside the transaction the
    /// idempotency middleware opened, so key, effect and outbox row commit or roll back together.
    /// </summary>
    Task<Guid> WriteAsync(OutboxEvent evt, CancellationToken ct);
}

/// <summary>Default <see cref="IOutboxWriter"/>: adds an <see cref="OutboxMessage"/> to the scoped DbContext.</summary>
public sealed class OutboxWriter<TDbContext>(TDbContext db, TimeProvider clock) : IOutboxWriter
    where TDbContext : DbContext
{
    public Task<Guid> WriteAsync(OutboxEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ct.ThrowIfCancellationRequested();

        var message = new OutboxMessage(
            evt.AggregateType, evt.AggregateId, evt.SequenceNumber, evt.EventType, evt.PayloadJson, clock.GetUtcNow());
        db.Set<OutboxMessage>().Add(message);
        return Task.FromResult(message.Id);
    }
}

