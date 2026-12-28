using IdemPipeline.Inbox;
using IdemPipeline.Sample.Persistence;
using IdemPipeline.Sample.Notifications;
using IdemPipeline.Outbox;
using IdemPipeline.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IdemPipeline.Sample.Notifications;

/// <summary>
/// Real persistence consumer: turns every outbox event into one <see cref="Notification"/> row.
/// Runs inside the inbox transaction (see <see cref="IInboxConsumer"/>), so the notification commits together
/// with the inbox row and the sequence update, or not at all.
///
/// The insert is <c>ON CONFLICT DO NOTHING</c> on (ConsumerName, MessageId), not an EF insert that catches
/// 23505: in PostgreSQL a unique violation aborts the surrounding transaction, which here would make the
/// inbox's own commit fail. A conflict means the inbox already deduped this message (or its row was pruned),
/// so skipping is correct. The inbox remains the primary dedupe (invariant #4); this index is the backstop.
/// </summary>
public sealed partial class NotificationConsumer(
    SampleDbContext db,
    TimeProvider clock,
    ILogger<NotificationConsumer> logger) : IInboxConsumer
{
    public const string Name = "notification";

    public string ConsumerName => Name;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        var now = clock.GetUtcNow();
        var notificationId = Guid.CreateVersion7();

        // Every value is a bind parameter. Payload is jsonb, so it goes through CAST like DeadLetterWriter does.
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Notifications"
                ("Id", "ConsumerName", "MessageId", "AggregateType", "AggregateId", "Payload", "CreatedAt")
            VALUES
                ({notificationId}, {Name}, {message.Id}, {message.AggregateType}, {message.AggregateId}, CAST({message.Payload} AS jsonb), {now})
            ON CONFLICT ("ConsumerName", "MessageId") DO NOTHING
            """, ct);

        if (inserted == 0)
        {
            LogDuplicateSkipped(logger, message.Id);
            return;
        }

        LogCreated(logger, message.Id);
    }

    // Ids only, never the payload.
    [LoggerMessage(Level = LogLevel.Information, Message = "notification: Notification row created for message {MessageId}")]
    private static partial void LogCreated(ILogger logger, Guid messageId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "notification: message {MessageId} already has a Notification row; skipped.")]
    private static partial void LogDuplicateSkipped(ILogger logger, Guid messageId);
}
