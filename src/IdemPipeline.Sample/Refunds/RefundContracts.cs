namespace IdemPipeline.Sample.Refunds;

public sealed record CreateRefundRequest(Guid ChargeId, decimal Amount, string? Currency);

public sealed record RefundResponse(Guid RefundId, Guid ChargeId, decimal Amount, string Currency);

/// <summary>Outbox payload for the RefundCreated event. <c>tenantId</c> scopes dead-letter rows to their tenant.</summary>
public sealed record RefundCreatedEvent(Guid RefundId, Guid ChargeId, decimal Amount, string Currency, string TenantId);

public sealed record RefundDetails(Guid RefundId, Guid ChargeId, decimal Amount, string Currency, DateTimeOffset CreatedAt);

public sealed record RefundListResponse(IReadOnlyList<RefundDetails> Refunds);
