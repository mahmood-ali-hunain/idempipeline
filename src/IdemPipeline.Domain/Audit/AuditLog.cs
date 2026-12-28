namespace IdemPipeline.Domain.Audit;

/// <summary>
/// Who did what to which target. Written in the same transaction as the operator action it describes,
/// so an audit row exists if and only if the action committed. Never stores payloads or secrets.
/// </summary>
public sealed class AuditLog
{
    public const int MaxActionLength = 64;
    public const int MaxTargetLength = 255;

    // EF Core materialization.
    private AuditLog()
    {
        ActorRole = null!;
        Action = null!;
        TargetType = null!;
    }

    public AuditLog(
        string? actorKeyId, string actorRole, string action, string targetType, string? targetId,
        string? tenantId, string? sourceIp, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorRole);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetType);

        Id = Guid.CreateVersion7();
        ActorKeyId = actorKeyId;
        ActorRole = actorRole;
        Action = action;
        TargetType = targetType;
        TargetId = targetId;
        TenantId = tenantId;
        SourceIp = sourceIp;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string? ActorKeyId { get; private set; }

    public string ActorRole { get; private set; }

    public string Action { get; private set; }

    public string TargetType { get; private set; }

    public string? TargetId { get; private set; }

    public string? TenantId { get; private set; }

    public string? SourceIp { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}
