namespace IdemPipeline.Domain.Outbox;

/// <summary>
/// An event waiting to be published. Always inserted in the same transaction as the business
/// effect it describes, so the two commit or roll back together.
/// </summary>
public sealed class OutboxMessage
{
    // EF Core materialization.
    private OutboxMessage()
    {
        AggregateType = null!;
        AggregateId = null!;
        EventType = null!;
        Payload = null!;
    }

    public OutboxMessage(
        string aggregateType,
        string aggregateId,
        long sequenceNumber,
        string eventType,
        string payload,
        DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequenceNumber);

        // Id doubles as the MessageId consumers dedupe on (consumer dedupe key).
        Id = Guid.CreateVersion7();
        AggregateType = aggregateType;
        AggregateId = aggregateId;
        SequenceNumber = sequenceNumber;
        EventType = eventType;
        Payload = payload;
        Status = OutboxStatus.Pending;
        Attempts = 0;
        NextAttemptAt = createdAt;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string AggregateType { get; private set; }

    public string AggregateId { get; private set; }

    /// <summary>Per-aggregate version; strictly increasing, unique per aggregate.</summary>
    public long SequenceNumber { get; private set; }

    public string EventType { get; private set; }

    /// <summary>JSON payload, stored as jsonb.</summary>
    public string Payload { get; private set; }

    public OutboxStatus Status { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset? NextAttemptAt { get; private set; }

    public DateTimeOffset? DeadLetteredAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>
    /// Fencing token: a fresh value at every claim, null whenever the row is not claimed.
    /// A dispatcher may write a final status only while the stored token still equals the one it
    /// was given at claim time. If its lease expired and another dispatcher re-claimed the row, the
    /// tokens differ and the stale write is skipped.
    /// </summary>
    public Guid? LeaseToken { get; private set; }

    /// <summary>A dispatcher claimed the row. Until <paramref name="leaseUntil"/> no other dispatcher will.</summary>
    /// <param name="leaseToken">Fresh per claim; the fence for the final status write.</param>
    public void MarkProcessing(DateTimeOffset leaseUntil, Guid leaseToken)
    {
        Status = OutboxStatus.Processing;
        NextAttemptAt = leaseUntil;
        LeaseToken = leaseToken;
    }

    public void MarkDispatched()
    {
        Status = OutboxStatus.Dispatched;
        NextAttemptAt = null;
        LeaseToken = null;
    }

    /// <summary>
    /// Records a failed publish attempt: back to Pending with a backoff, or DeadLettered once
    /// <paramref name="maxAttempts"/> is reached. Returns true when the message was dead-lettered.
    /// </summary>
    /// <param name="backoff">Delay before the next attempt, given the attempt count after this failure.</param>
    public bool RecordFailure(DateTimeOffset now, int maxAttempts, Func<int, TimeSpan> backoff)
    {
        ArgumentNullException.ThrowIfNull(backoff);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);

        Attempts++;
        LeaseToken = null;
        if (Attempts >= maxAttempts)
        {
            Status = OutboxStatus.DeadLettered;
            DeadLetteredAt = now;
            NextAttemptAt = null;
            return true;
        }

        Status = OutboxStatus.Pending;
        NextAttemptAt = now + backoff(Attempts);
        return false;
    }

    /// <summary>
    /// Sends the message back through the normal dispatcher path with its ORIGINAL id, so consumer
    /// inboxes still recognize it. Never a new message.
    /// </summary>
    public void ResetForReplay(DateTimeOffset now)
    {
        Status = OutboxStatus.Pending;
        Attempts = 0;
        NextAttemptAt = now;
        DeadLetteredAt = null;
        LeaseToken = null;
    }
}
