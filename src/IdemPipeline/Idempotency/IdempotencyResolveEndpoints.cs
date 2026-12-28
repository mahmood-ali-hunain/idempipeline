using IdemPipeline.Audit;
using IdemPipeline.Security;
using IdemPipeline.Idempotency;
using IdemPipeline.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Idempotency;

public sealed record ResolveIdempotencyRequest(string? Resolution);

public sealed record ResolveIdempotencyResponse(string IdempotencyKey, string Resolution);

/// <summary>
/// Operator reconciliation for keys left <see cref="IdempotencyStatus.Uncertain"/>.
///
/// This is a POST, so the idempotency middleware applies like everywhere else (invariant #1): the
/// resolve call needs its OWN <c>Idempotency-Key</c> (for example <c>resolve-&lt;key&gt;</c>) besides
/// <c>X-Tenant-Id</c>, and a repeated resolve call with that key is answered from storage.
/// The state change is one conditional statement (<c>WHERE Status = 'Uncertain'</c>): of two racing
/// resolves, one changes the row and the other sees 0 rows. The follow-up read only picks 404 vs 409.
/// </summary>
public static class IdempotencyResolveEndpoints
{
    public const string Confirmed = "confirmed";
    public const string NotApplied = "not-applied";

    internal static void MapIdempotencyResolveEndpoints(IEndpointRouteBuilder app, AdminEndpointOptions options)
    {
        var resolve = app.MapPost("/api/idempotency/{key}/resolve", ResolveAsync).RequireAuthorization(options.TenantAuthorizationPolicy);
        options.ApplyTenantWriteRateLimit(resolve);
    }

    private static async Task<IResult> ResolveAsync(
        string key,
        HttpContext httpContext,
        ResolveIdempotencyRequest request,
        IdempotencyContext idempotency,
        DbContext db,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var resolution = request.Resolution?.Trim().ToLowerInvariant();
        if (resolution is not (Confirmed or NotApplied))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["resolution"] = [$"Resolution must be '{Confirmed}' or '{NotApplied}'."],
            });
        }

        var tenantId = idempotency.TenantId;
        var target = db.Set<IdempotencyKey>().Where(k =>
            k.TenantId == tenantId && k.Key == key && k.Status == IdempotencyStatus.Uncertain);

        int affected;
        if (resolution == Confirmed)
        {
            // The external effect did happen: settle the key. Retries then get a 200 replay with no body.
            // The local rows were discarded when the key went Uncertain; confirming doesn't recreate them.
            var now = clock.GetUtcNow();
            affected = await target.ExecuteUpdateAsync(s => s
                    .SetProperty(k => k.Status, IdempotencyStatus.Completed)
                    .SetProperty(k => k.ResponseJson, (string?)null)
                    .SetProperty(k => k.CompletedAt, now),
                cancellationToken);
        }
        else
        {
            // The effect did not happen: free the key so the client can retry it from scratch.
            affected = await target.ExecuteDeleteAsync(cancellationToken);
        }

        if (affected == 1)
        {
            // Same transaction as the resolution (the middleware commits it); no payload, only ids.
            db.Set<AuditLog>().Add(AuditEndpoints.Create(httpContext, clock, AuditEndpoints.IdempotencyResolveAction,
                "IdempotencyKey", $"{key}:{resolution}", tenantId));
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Ok(new ResolveIdempotencyResponse(key, resolution));
        }

        // Non-2xx: the middleware rolls back the resolve call's own key row, so it can be retried.
        var exists = await db.Set<IdempotencyKey>().AnyAsync(k => k.TenantId == tenantId && k.Key == key, cancellationToken);
        return exists
            ? TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Key is not uncertain",
                detail: "Only an idempotency key in Uncertain status can be resolved.")
            : TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Idempotency key not found",
                detail: "No idempotency key with this value exists for this tenant.");
    }
}
