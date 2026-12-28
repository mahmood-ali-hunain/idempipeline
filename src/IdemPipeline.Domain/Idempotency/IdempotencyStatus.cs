namespace IdemPipeline.Domain.Idempotency;

public enum IdempotencyStatus
{
    /// <summary>The key row is inserted and the request is being processed in the same transaction.</summary>
    InProgress = 0,

    /// <summary>The business effect committed; <see cref="IdempotencyKey.ResponseJson"/> holds the response to replay.</summary>
    Completed = 1,

    /// <summary>
    /// The endpoint reported that an external side effect may or may not have happened
    /// (<see cref="UncertainOutcomeException"/>). Retries with this key get 409 until an operator
    /// resolves it via <c>POST /api/idempotency/{key}/resolve</c>.
    /// </summary>
    Uncertain = 2,
}
