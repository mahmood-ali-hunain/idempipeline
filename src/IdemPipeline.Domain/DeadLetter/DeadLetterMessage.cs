namespace IdemPipeline.Domain.DeadLetter;

/// <summary>
/// A message parked for a human: the outbox gave up publishing it, or a consumer quarantined it
/// (out of order). It keeps the ORIGINAL message id, so a replay re-enters the normal path and the
/// consumer inbox still recognizes it. One row per (SourceType, SourceMessageId).
/// </summary>
public sealed class DeadLetterMessage
{
    public const string OutboxSource = "Outbox";
    public const string InboxSource = "Inbox";

    public const string MaxAttemptsExceeded = "max_attempts_exceeded";
    public const string OutOfOrder = "out_of_order";
    public const string StaleSequence = "stale_sequence";

    public const int MaxErrorMessageLength = 2000;

    // EF Core materialization.
    private DeadLetterMessage()
    {
        SourceType = null!;
        AggregateType = null!;
        AggregateId = null!;
        ErrorCode = null!;
        ErrorMessage = null!;
        Payload = null!;
    }

    public DeadLetterMessage(
        string sourceType,
        Guid sourceMessageId,
        string? tenantId,
        string aggregateType,
        string aggregateId,
        long? sequenceNumber,
        string? consumerName,
        string errorCode,
        string errorMessage,
        string payload,
        DateTimeOffset deadLetteredAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        ArgumentNullException.ThrowIfNull(errorMessage);

        Id = Guid.CreateVersion7();
        SourceType = sourceType;
        SourceMessageId = sourceMessageId;
        TenantId = tenantId;
        AggregateType = aggregateType;
        AggregateId = aggregateId;
        SequenceNumber = sequenceNumber;
        ConsumerName = consumerName;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage.Length <= MaxErrorMessageLength ? errorMessage : errorMessage[..MaxErrorMessageLength];
        Payload = payload;
        DeadLetteredAt = deadLetteredAt;
    }

    public Guid Id { get; private set; }

    /// <summary><see cref="OutboxSource"/> or <see cref="InboxSource"/>.</summary>
    public string SourceType { get; private set; }

    /// <summary>The original outbox message id.</summary>
    public Guid SourceMessageId { get; private set; }

    /// <summary>From the payload's <c>tenantId</c>, when it has one.</summary>
    public string? TenantId { get; private set; }

    public string AggregateType { get; private set; }

    public string AggregateId { get; private set; }

    public long? SequenceNumber { get; private set; }

    /// <summary>The consumer that quarantined it; null for outbox dead letters.</summary>
    public string? ConsumerName { get; private set; }

    public string ErrorCode { get; private set; }

    public string ErrorMessage { get; private set; }

    /// <summary>JSON payload, stored as jsonb.</summary>
    public string Payload { get; private set; }

    public DateTimeOffset DeadLetteredAt { get; private set; }

    public DateTimeOffset? ReplayedAt { get; private set; }

    /// <summary>Set by the atomic claim that lets exactly one replay request through.</summary>
    public DateTimeOffset? ReplayClaimedAt { get; private set; }

    public void MarkReplayed(DateTimeOffset at) => ReplayedAt = at;
}
