namespace IdemPipeline.Sample.Charges;

/// <summary>Business effect: money taken from a customer. Must exist at most once per idempotency key.</summary>
public sealed class Charge
{
    public const int CurrencyLength = 3;

    // EF Core materialization.
    private Charge()
    {
        TenantId = null!;
        IdempotencyKey = null!;
        Currency = null!;
    }

    public Charge(string tenantId, string idempotencyKey, decimal amount, string currency, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        if (!IsValidCurrency(currency))
        {
            throw new ArgumentException("Currency must be a 3-letter ISO 4217 code.", nameof(currency));
        }

        Id = Guid.CreateVersion7();
        TenantId = tenantId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency.ToUpperInvariant();
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string TenantId { get; private set; }

    public string IdempotencyKey { get; private set; }

    public decimal Amount { get; private set; }

    public string Currency { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static bool IsValidCurrency(string? currency) =>
        currency is { Length: CurrencyLength } && currency.All(char.IsAsciiLetter);
}
