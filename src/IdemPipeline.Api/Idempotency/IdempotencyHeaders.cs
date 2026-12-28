namespace IdemPipeline.Api.Idempotency;

public static class IdempotencyHeaders
{
    public const string IdempotencyKey = "Idempotency-Key";
    public const string TenantId = "X-Tenant-Id";

    /// <summary>Set to "true" on responses served from the idempotency cache.</summary>
    public const string Replayed = "Idempotency-Replayed";
}
