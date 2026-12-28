using IdemPipeline.Api.Charges;
using IdemPipeline.Domain.Outbox;

namespace IdemPipeline.Tests.Infrastructure;

/// <summary>Builders for outbox messages that tests seed directly, bypassing the HTTP endpoint.</summary>
public static class TestMessages
{
    /// <summary>A Pending ChargeCreated message, due immediately (NextAttemptAt = CreatedAt = now - 1 s by default).</summary>
    public static OutboxMessage ChargeCreated(
        string? aggregateId = null,
        long sequenceNumber = 1,
        DateTimeOffset? createdAt = null,
        string? tenantId = null)
    {
        aggregateId ??= Guid.NewGuid().ToString();
        tenantId ??= $"tenant-{Guid.NewGuid():N}";
        var payload = $$"""{"chargeId":"{{aggregateId}}","tenantId":"{{tenantId}}","amount":1.00,"currency":"USD"}""";

        return new OutboxMessage(
            ChargeEndpoints.AggregateType,
            aggregateId,
            sequenceNumber,
            ChargeEndpoints.ChargeCreatedEventType,
            payload,
            createdAt ?? DateTimeOffset.UtcNow.AddSeconds(-1));
    }
}
