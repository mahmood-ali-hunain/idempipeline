using IdemPipeline.Audit;
using IdemPipeline.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Security;

public sealed record AuditItem(
    Guid Id, string? ActorKeyId, string ActorRole, string Action, string TargetType, string? TargetId,
    string? TenantId, string? SourceIp, DateTimeOffset CreatedAt);

public sealed record AuditListResponse(IReadOnlyList<AuditItem> Items);

public static class AuditEndpoints
{
    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    public const string DlqReplayAction = "dlq.replay";
    public const string IdempotencyResolveAction = "idempotency.resolve";

    internal static void MapAuditEndpoints(IEndpointRouteBuilder app, AdminEndpointOptions options)
    {
        var list = app.MapGet("/api/audit", ListAsync).RequireAuthorization(options.RequireAuthorizationPolicy);
        options.ApplyAdminRateLimit(list);
    }

    /// <summary>
    /// Builds an audit row for the current principal. Only ids and the actor are recorded, never a payload.
    /// Add it to the DbContext of the request's transaction so it commits (or rolls back) with the action.
    /// </summary>
    public static AuditLog Create(
        HttpContext context, TimeProvider clock, string action, string targetType, string? targetId, string? tenantId) =>
        new(
            context.User.FindFirst(SecurityClaims.KeyId)?.Value,
            context.User.FindFirst(SecurityClaims.Role)?.Value ?? "unknown",
            action,
            targetType,
            targetId,
            tenantId,
            context.Connection.RemoteIpAddress?.ToString(),
            clock.GetUtcNow());

    private static async Task<IResult> ListAsync(
        DbContext db, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        if (!TenantContext.TryReadLimit(limit, DefaultListLimit, MaxListLimit, out var take, out var problem))
        {
            return problem!;
        }

        var items = await db.Set<AuditLog>()
            .AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .Take(take)
            .Select(a => new AuditItem(a.Id, a.ActorKeyId, a.ActorRole, a.Action, a.TargetType, a.TargetId, a.TenantId, a.SourceIp, a.CreatedAt))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new AuditListResponse(items));
    }
}
