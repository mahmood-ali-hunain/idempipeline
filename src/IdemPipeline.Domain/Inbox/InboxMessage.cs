namespace IdemPipeline.Domain.Inbox;

/// <summary>
/// "Consumer X has applied message Y." Written in the same transaction as the consumer's effect;
/// the unique index on (ConsumerName, MessageId) is what makes a redelivery a no-op.
/// </summary>
public sealed class InboxMessage
{
    public const int MaxConsumerNameLength = 128;

    // EF Core materialization.
    private InboxMessage()
    {
        ConsumerName = null!;
    }

    public InboxMessage(string consumerName, Guid messageId, DateTimeOffset processedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(consumerName.Length, MaxConsumerNameLength, nameof(consumerName));

        Id = Guid.CreateVersion7();
        ConsumerName = consumerName;
        MessageId = messageId;
        ProcessedAt = processedAt;
    }

    public Guid Id { get; private set; }

    public string ConsumerName { get; private set; }

    /// <summary>The outbox message's id, stable across redeliveries and replays.</summary>
    public Guid MessageId { get; private set; }

    public DateTimeOffset ProcessedAt { get; private set; }
}
