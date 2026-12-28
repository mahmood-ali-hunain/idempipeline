using IdemPipeline.Audit;
using IdemPipeline.Outbox;
using IdemPipeline.Idempotency;
using IdemPipeline.Security;
using IdemPipeline.Persistence;
using IdemPipeline.Telemetry;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IdemPipeline.DeadLetter;

public sealed record DlqItem(
    Guid Id, string SourceType, Guid SourceMessageId, string ErrorCode, string ErrorMessage, DateTimeOffset DeadLetteredAt);

public sealed record DlqListResponse(IReadOnlyList<DlqItem> Items);

public sealed record DlqReplayResponse(bool Replayed, Guid Id);

/// <summary>
/// Dead-letter inspection and replay. A replay never calls a consumer: it puts the ORIGINAL outbox
/// row back to Pending, so the message re-enters through the dispatcher and the consumer inbox and
/// ordering checks (invariant #6). The replay request is itself behind the idempotency middleware,
/// so a double-clicked "Replay" with the same key is answered from storage.
/// </summary>
public static class DlqEndpoints
{
    /// <summary>
    /// What tenants see instead of the stored exception text, which can name hosts, connection strings or SQL.
    /// The raw text stays in DeadLetterMessages.ErrorMessage (and the server logs); no endpoint returns it.
    /// ErrorCode is one of the fixed DeadLetterMessage constants, so it is safe to show.
    /// </summary>
    public const string GenericErrorMessage = "Processing failed";

    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    internal static void MapDlqEndpoints(IEndpointRouteBuilder app, AdminEndpointOptions options)
    {
        app.MapGet("/api/dlq", ListAsync).RequireAuthorization(options.TenantAuthorizationPolicy);
        var replay = app.MapPost("/api/dlq/{id:guid}/replay", ReplayAsync).RequireAuthorization(options.RequireAuthorizationPolicy);
        options.ApplyAdminRateLimit(replay);
    }

    /// <summary>Un-replayed rows of the caller's tenant, plus rows with no tenant (payload had none).</summary>
    private static async Task<IResult> ListAsync(
        HttpRequest httpRequest,
        DbContext db,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        if (!TenantContext.TryRead(httpRequest, out var tenantId, out var problem)
            || !TenantContext.TryReadLimit(limit, DefaultListLimit, MaxListLimit, out var take, out problem))
        {
            return problem!;
        }

        var items = await db.Set<DeadLetterMessage>()
            .AsNoTracking()
            .Where(d => d.ReplayedAt == null && (d.TenantId == null || d.TenantId == tenantId))
            .OrderByDescending(d => d.DeadLetteredAt)
            .Take(take)
            .Select(d => new DlqItem(d.Id, d.SourceType, d.SourceMessageId, d.ErrorCode, GenericErrorMessage, d.DeadLetteredAt))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new DlqListResponse(items));
    }

    /// <summary>
    /// Runs inside the idempotency middleware's transaction. The conditional UPDATE is the only
    /// thing that grants the replay: of N concurrent requests, one claims the row and the rest see
    /// 0 rows (409). The read before it only produces the 404; it never decides ownership.
    /// </summary>
    private static async Task<IResult> ReplayAsync(
        Guid id,
        HttpContext httpContext,
        IdempotencyContext idempotency,
        DbContext db,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var deadLetter = await db.Set<DeadLetterMessage>().SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (deadLetter is null
            || deadLetter.ReplayedAt is not null
            || (deadLetter.TenantId is not null && deadLetter.TenantId != idempotency.TenantId))
        {
            return NotFound();
        }

        var now = clock.GetUtcNow();
        int claimed;
        try
        {
            claimed = await db.Database.ExecuteSqlAsync($"""
                UPDATE "DeadLetterMessages"
                SET "ReplayClaimedAt" = {now}
                WHERE "Id" = {id} AND "ReplayedAt" IS NULL AND "ReplayClaimedAt" IS NULL
                """, cancellationToken);
        }
        catch (Exception ex) when (IsLockTimeout(ex))
        {
            // Another replay holds the row past lock_timeout; it will win or roll back.
            return AlreadyClaimed();
        }

        if (claimed == 0)
        {
            return AlreadyClaimed();
        }

        var outboxMessage = await db.Set<OutboxMessage>().SingleOrDefaultAsync(m => m.Id == deadLetter.SourceMessageId, cancellationToken);
        if (outboxMessage is null)
        {
            // Non-2xx: the middleware rolls the claim back.
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Source message not found",
                detail: "The outbox message this dead letter refers to no longer exists.");
        }

        outboxMessage.ResetForReplay(now);
        deadLetter.MarkReplayed(now);
        // Same transaction as the replay itself: the audit row exists only if the replay committed.
        db.Set<AuditLog>().Add(AuditEndpoints.Create(httpContext, clock, AuditEndpoints.DlqReplayAction, "DeadLetter", id.ToString(), idempotency.TenantId));
        await db.SaveChangesAsync(cancellationToken);

        // Counted at claim time; the middleware commits right after this returns.
        IdemPipelineMetrics.DlqReplays.Add(1, new KeyValuePair<string, object?>("source", deadLetter.SourceType));
        return TypedResults.Ok(new DlqReplayResponse(true, id));
    }

    private static IResult NotFound() =>
        TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Dead letter not found",
            detail: "No un-replayed dead letter with this id exists for this tenant.");

    private static IResult AlreadyClaimed() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Replay already in progress",
            detail: "Another request has claimed or completed the replay of this dead letter.");

    private static bool IsLockTimeout(Exception ex) =>
        ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
        || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable };
}
