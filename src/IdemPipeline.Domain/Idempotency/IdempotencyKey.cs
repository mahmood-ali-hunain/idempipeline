namespace IdemPipeline.Domain.Idempotency;

/// <summary>
/// One row per (TenantId, Key). The database's unique index on that pair is the concurrency
/// primitive: whoever inserts the row first owns the request; everyone else is a duplicate.
/// </summary>
public sealed class IdempotencyKey
{
    public const int MaxTenantIdLength = 64;
    public const int MaxKeyLength = 255;

    // EF Core materialization.
    private IdempotencyKey()
    {
        TenantId = null!;
        Key = null!;
        RequestHash = null!;
    }

    public IdempotencyKey(string tenantId, string key, string requestHash, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestHash);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tenantId.Length, MaxTenantIdLength, nameof(tenantId));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(key.Length, MaxKeyLength, nameof(key));

        Id = Guid.CreateVersion7();
        TenantId = tenantId;
        Key = key;
        RequestHash = requestHash;
        Status = IdempotencyStatus.InProgress;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string TenantId { get; private set; }

    public string Key { get; private set; }

    /// <summary>Lower-case hex SHA-256 fingerprint of the request (method, path, body).</summary>
    public string RequestHash { get; private set; }

    /// <summary>The successful response body to replay. Null while in progress or when the body was empty.</summary>
    public string? ResponseJson { get; private set; }

    public IdempotencyStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public void Complete(string? responseJson, DateTimeOffset completedAt)
    {
        if (Status == IdempotencyStatus.Completed)
        {
            throw new InvalidOperationException("Idempotency key is already completed.");
        }

        ResponseJson = string.IsNullOrEmpty(responseJson) ? null : responseJson;
        Status = IdempotencyStatus.Completed;
        CompletedAt = completedAt;
    }

    /// <summary>The outcome is unknown; no response is stored. Only valid while the request is in progress.</summary>
    public void MarkUncertain(DateTimeOffset at)
    {
        if (Status != IdempotencyStatus.InProgress)
        {
            throw new InvalidOperationException($"Only an in-progress key can become uncertain (status: {Status}).");
        }

        ResponseJson = null;
        Status = IdempotencyStatus.Uncertain;
        CompletedAt = at;
    }
}
