using IdemPipeline.Sample.Charges;

namespace IdemPipeline.Sample.Refunds;

/// <summary>
/// Business effect: money returned to a customer. Like <see cref="Charge"/>, it must exist at most
/// once per (tenant, idempotency key).
/// </summary>
public sealed class Refund
{
    // EF Core materialization.
    private Refund()
    {
        TenantId = null!;
        IdempotencyKey = null!;
        Currency = null!;
    }

    public Refund(string tenantId, string idempotencyKey, Guid chargeId, decimal amount, string currency, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfEqual(chargeId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        if (!Charge.IsValidCurrency(currency))
        {
            throw new ArgumentException("Currency must be a 3-letter ISO 4217 code.", nameof(currency));
        }

        Id = Guid.CreateVersion7();
        TenantId = tenantId;
        IdempotencyKey = idempotencyKey;
        ChargeId = chargeId;
        Amount = amount;
        Currency = currency.ToUpperInvariant();
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string TenantId { get; private set; }

    public string IdempotencyKey { get; private set; }

    /// <summary>The charge being refunded. Not a foreign key (the model has none), and not checked for existence.</summary>
    public Guid ChargeId { get; private set; }

    public decimal Amount { get; private set; }

    public string Currency { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}
