namespace IdemPipeline.Domain.Outbox;

public enum OutboxStatus
{
    /// <summary>Committed with the business effect, waiting for the dispatcher.</summary>
    Pending = 0,

    /// <summary>Published to the transport at least once.</summary>
    Dispatched = 1,

    /// <summary>Gave up after repeated publish failures; needs a human or a replay.</summary>
    DeadLettered = 2,

    /// <summary>
    /// Claimed by a dispatcher. <see cref="OutboxMessage.NextAttemptAt"/> holds the claim's lease
    /// expiry: if the dispatcher dies mid-publish, the row is claimable again once the lease runs out.
    /// </summary>
    Processing = 3,
}
