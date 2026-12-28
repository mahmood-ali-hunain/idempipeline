namespace IdemPipeline.Sample.Notifications;

/// <summary>
/// A persisted notification derived from an outbox event: the effect of the "notification" inbox consumer.
/// Unique on (ConsumerName, MessageId), so one message can produce at most one notification per consumer,
/// even if the inbox row were ever lost (for example, pruned) and the message delivered again.
/// </summary>
public sealed class Notification
{
    public const int MaxConsumerNameLength = 128;

    // EF Core materialization.
    private Notification()
    {
        ConsumerName = null!;
        AggregateType = null!;
        AggregateId = null!;
        Payload = null!;
    }

    public Notification(
        string consumerName, Guid messageId, string aggregateType, string aggregateId, string payload, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(consumerName.Length, MaxConsumerNameLength, nameof(consumerName));
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);

        Id = Guid.CreateVersion7();
        ConsumerName = consumerName;
        MessageId = messageId;
        AggregateType = aggregateType;
        AggregateId = aggregateId;
        Payload = payload;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string ConsumerName { get; private set; }

    /// <summary>The outbox message's id, stable across redeliveries and replays.</summary>
    public Guid MessageId { get; private set; }

    public string AggregateType { get; private set; }

    public string AggregateId { get; private set; }

    /// <summary>The outbox event's JSON payload, copied as is (jsonb).</summary>
    public string Payload { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}
