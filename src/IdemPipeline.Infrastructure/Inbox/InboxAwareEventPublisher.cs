using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.DeadLetter;
using IdemPipeline.Infrastructure.Outbox;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IdemPipeline.Infrastructure.Inbox;

/// <summary>
/// Delivers an outbox message to every in-process <see cref="IInboxConsumer"/>, each in its own
/// transaction on the scoped DbContext:
///
/// 1. INSERT the inbox row ON CONFLICT DO NOTHING. 0 rows → already applied by this consumer → skip.
/// 2. Ensure the consumer's AggregateSequence row exists (ON CONFLICT DO NOTHING, starting at 0)
///    and lock it FOR UPDATE, so two deliveries for the same aggregate are serialized.
/// 3. sequence == last + 1 → advance the sequence, run the consumer, commit.
///    Anything else → roll back (no inbox row, no effect) and quarantine the message in the DLQ.
///
/// No check-then-act anywhere: unique indexes and row locks decide. A consumer failure rolls back
/// its own transaction and propagates, so the dispatcher retries (and the inbox absorbs the
/// consumers that already succeeded).
/// </summary>
public sealed partial class InboxAwareEventPublisher(
    ILogger<InboxAwareEventPublisher> logger,
    IEnumerable<IInboxConsumer> consumers,
    IdemPipelineDbContext db,
    LoggingEventPublisher transportLog,
    TimeProvider clock) : IEventPublisher
{
    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        await transportLog.PublishAsync(message, ct);

        foreach (var consumer in consumers)
        {
            await DeliverAsync(consumer, message, ct);
        }
    }

    private async Task DeliverAsync(IInboxConsumer consumer, OutboxMessage message, CancellationToken ct)
    {
        var consumerName = consumer.ConsumerName;
        var now = clock.GetUtcNow();
        long lastProcessed;

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            try
            {
                var inserted = await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "InboxMessages" ("Id", "ConsumerName", "MessageId", "ProcessedAt")
                    VALUES ({Guid.CreateVersion7()}, {consumerName}, {message.Id}, {now})
                    ON CONFLICT ("ConsumerName", "MessageId") DO NOTHING
                    """, ct);

                if (inserted == 0)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    LogDuplicateSkipped(logger, consumerName, message.Id);
                    return;
                }

                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "AggregateSequences" ("Id", "ConsumerName", "AggregateType", "AggregateId", "LastProcessedSequence", "UpdatedAt")
                    VALUES ({Guid.CreateVersion7()}, {consumerName}, {message.AggregateType}, {message.AggregateId}, 0, {now})
                    ON CONFLICT ("ConsumerName", "AggregateType", "AggregateId") DO NOTHING
                    """, ct);

                var locked = await db.Database.SqlQuery<long>($"""
                    SELECT "LastProcessedSequence" AS "Value" FROM "AggregateSequences"
                    WHERE "ConsumerName" = {consumerName} AND "AggregateType" = {message.AggregateType} AND "AggregateId" = {message.AggregateId}
                    FOR UPDATE
                    """).ToListAsync(ct);
                lastProcessed = locked.Single();

                if (message.SequenceNumber == lastProcessed + 1)
                {
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE "AggregateSequences"
                        SET "LastProcessedSequence" = {message.SequenceNumber}, "UpdatedAt" = {now}
                        WHERE "ConsumerName" = {consumerName} AND "AggregateType" = {message.AggregateType} AND "AggregateId" = {message.AggregateId}
                        """, ct);

                    await consumer.HandleAsync(message, ct);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return;
                }

                // Out of line: undo the inbox row and the sequence upsert. Nothing is applied.
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
                throw;
            }
        }

        // Quarantine outside the rolled-back transaction, so the DLQ row survives it.
        db.ChangeTracker.Clear();
        var expected = lastProcessed + 1;
        var errorCode = message.SequenceNumber > expected ? DeadLetterMessage.OutOfOrder : DeadLetterMessage.StaleSequence;
        await DeadLetterWriter.UpsertAsync(db, new DeadLetterMessage(
            DeadLetterMessage.InboxSource,
            message.Id,
            DeadLetterWriter.TryGetTenantId(message.Payload),
            message.AggregateType,
            message.AggregateId,
            message.SequenceNumber,
            consumerName,
            errorCode,
            $"Expected sequence {expected}, got {message.SequenceNumber}",
            message.Payload,
            now), ct);

        LogQuarantined(logger, consumerName, message.Id, message.AggregateType, message.AggregateId, message.SequenceNumber, expected);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Consumer {ConsumerName} already processed message {MessageId}; skipped.")]
    private static partial void LogDuplicateSkipped(ILogger logger, string consumerName, Guid messageId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Consumer {ConsumerName} quarantined message {MessageId} for {AggregateType}/{AggregateId}: seq {SequenceNumber}, expected {ExpectedSequence}.")]
    private static partial void LogQuarantined(
        ILogger logger, string consumerName, Guid messageId, string aggregateType, string aggregateId, long sequenceNumber, long expectedSequence);
}
