namespace IdemPipeline.Domain.Ordering;

/// <summary>
/// The last sequence number a consumer applied for one aggregate. The next event is applied only
/// if its sequence is exactly <see cref="LastProcessedSequence"/> + 1; anything else is quarantined.
/// Tracked per consumer: each consumer has its own position in an aggregate's history.
/// </summary>
public sealed class AggregateSequence
{
    // EF Core materialization.
    private AggregateSequence()
    {
        ConsumerName = null!;
        AggregateType = null!;
        AggregateId = null!;
    }

    public AggregateSequence(string consumerName, string aggregateType, string aggregateId, long lastProcessedSequence, DateTimeOffset updatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentOutOfRangeException.ThrowIfNegative(lastProcessedSequence);

        Id = Guid.CreateVersion7();
        ConsumerName = consumerName;
        AggregateType = aggregateType;
        AggregateId = aggregateId;
        LastProcessedSequence = lastProcessedSequence;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; private set; }

    public string ConsumerName { get; private set; }

    public string AggregateType { get; private set; }

    public string AggregateId { get; private set; }

    /// <summary>0 means nothing applied yet; the first event must be sequence 1.</summary>
    public long LastProcessedSequence { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
}
