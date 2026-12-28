namespace IdemPipeline.Domain.Idempotency;

/// <summary>
/// Thrown by an endpoint when it can't tell whether an external side effect happened (for example,
/// a provider call timed out after the request was sent). The idempotency middleware discards the
/// endpoint's local writes, marks the key <see cref="IdempotencyStatus.Uncertain"/>, and blocks retries
/// with that key until an operator reconciles it.
/// </summary>
public sealed class UncertainOutcomeException(string message) : Exception(message);
