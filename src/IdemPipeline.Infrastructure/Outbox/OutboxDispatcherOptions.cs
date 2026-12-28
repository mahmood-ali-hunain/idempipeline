using System.ComponentModel.DataAnnotations;

namespace IdemPipeline.Infrastructure.Outbox;

/// <summary>Bound from the "OutboxDispatcher" section and validated at startup.</summary>
public sealed class OutboxDispatcherOptions
{
    public const string SectionName = "OutboxDispatcher";

    /// <summary>Rows claimed per batch.</summary>
    [Range(1, 1000)]
    public int BatchSize { get; set; } = 50;

    /// <summary>Wait between polls when the last batch was empty.</summary>
    [Range(1, 60)]
    public int PollIntervalSeconds { get; set; } = 5;

    /// <summary>Publish attempts before a message is dead-lettered.</summary>
    [Range(1, 20)]
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Backoff(n) = min(BackoffBaseSeconds * 2^(n-1), BackoffMaxSeconds).</summary>
    [Range(1, 60)]
    public int BackoffBaseSeconds { get; set; } = 2;

    [Range(1, 3600)]
    public int BackoffMaxSeconds { get; set; } = 300;

    /// <summary>
    /// How long a claim (Status = Processing) is honored. A dispatcher that dies mid-batch leaves
    /// its rows in Processing; they become claimable again after this. A publish that outlives the
    /// lease may be published twice, which at-least-once delivery allows and the inbox absorbs.
    /// </summary>
    [Range(1, 3600)]
    public int ProcessingLeaseSeconds { get; set; } = 60;

    public TimeSpan Backoff(int attempts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempts);
        var shift = Math.Min(attempts - 1, 30);
        var seconds = Math.Min((long)BackoffBaseSeconds << shift, BackoffMaxSeconds);
        return TimeSpan.FromSeconds(seconds);
    }
}
