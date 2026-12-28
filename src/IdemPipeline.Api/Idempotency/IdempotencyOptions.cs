using System.ComponentModel.DataAnnotations;

namespace IdemPipeline.Api.Idempotency;

/// <summary>Bound from the "Idempotency" configuration section.</summary>
public sealed class IdempotencyOptions
{
    public const string SectionName = "Idempotency";

    /// <summary>
    /// How long a duplicate may wait on the unique index for the winning request's transaction
    /// before it gives up with 409 + Retry-After. Applied with a transaction-local
    /// <c>lock_timeout</c>. Must be at least 1: PostgreSQL treats 0 as "wait forever".
    /// </summary>
    [Range(1, 300)]
    public int LockTimeoutSeconds { get; set; } = 5;
}
