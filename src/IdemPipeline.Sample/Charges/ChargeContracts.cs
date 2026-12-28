namespace IdemPipeline.Sample.Charges;

public sealed record CreateChargeRequest(decimal Amount, string? Currency);

public sealed record ChargeResponse(Guid ChargeId, decimal Amount, string Currency);

/// <summary>
/// Outbox payload for the ChargeCreated event. <c>tenantId</c> lets dead-letter rows be scoped to
/// their tenant (GET /api/dlq).
/// </summary>
public sealed record ChargeCreatedEvent(Guid ChargeId, string TenantId, decimal Amount, string Currency);

public sealed record ChargeDetails(Guid ChargeId, decimal Amount, string Currency, DateTimeOffset CreatedAt);

public sealed record ChargeListResponse(IReadOnlyList<ChargeDetails> Charges);
