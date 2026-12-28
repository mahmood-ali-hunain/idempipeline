using System.ComponentModel.DataAnnotations;

namespace IdemPipeline.Infrastructure.Pruning;

/// <summary>Bound from the "IdempotencyPruning" section and validated at startup.</summary>
public sealed class IdempotencyPruningOptions
{
    public const string SectionName = "IdempotencyPruning";

    /// <summary>Hours between pruning runs. The first run happens one interval after startup.</summary>
    [Range(1, 168)]
    public int RunIntervalHours { get; set; } = 24;

    /// <summary>Completed and Uncertain idempotency keys older than this (by CompletedAt) are deleted.</summary>
    [Range(1, 365)]
    public int IdempotencyRetentionDays { get; set; } = 30;

    /// <summary>Inbox rows older than this (by ProcessedAt) are deleted.</summary>
    [Range(1, 365)]
    public int InboxRetentionDays { get; set; } = 30;

    /// <summary>Dispatched outbox rows older than this (by CreatedAt) are deleted.</summary>
    [Range(1, 90)]
    public int OutboxDispatchedRetentionDays { get; set; } = 7;
}
