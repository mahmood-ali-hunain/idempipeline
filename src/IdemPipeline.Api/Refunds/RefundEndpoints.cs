using System.Text.Json;
using IdemPipeline.Api.Idempotency;
using IdemPipeline.Api.Security;
using IdemPipeline.Domain.Charges;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Domain.Refunds;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Api.Refunds;

/// <summary>
/// The second aggregate. It goes through exactly the same machinery as charges: the idempotency middleware,
/// the transactional outbox, the dispatcher and the consumer inbox. Nothing in those is refund-specific.
///
/// A refund is validated against its charge (exists, same tenant, amount not above the charge, same currency),
/// but it is its OWN aggregate: its outbox events use AggregateType "Refund" and AggregateId = refund id, so its
/// sequence starts at 1. It is deliberately not sequenced against the Charge's event stream.
///
/// Not checked: the CUMULATIVE amount of several refunds against one charge. That needs a row lock on the charge
/// (or a sum under serializable isolation) and is out of scope here; see docs/SECURITY.md "Known limits".
/// </summary>
public static class RefundEndpoints
{
    public const string AggregateType = "Refund";
    public const string RefundCreatedEventType = "RefundCreated";

    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapRefundEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/refunds", CreateRefundAsync).RequireAuthorization(AuthPolicies.Tenant).RequireRateLimiting(RateLimitPolicies.TenantWrite);
        app.MapGet("/api/refunds", ListRefundsAsync).RequireAuthorization(AuthPolicies.Tenant);
        app.MapGet("/api/refunds/{id:guid}", GetRefundAsync).RequireAuthorization(AuthPolicies.Tenant);
        return app;
    }

    /// <summary>The tenant's refunds, newest first. Reads need X-Tenant-Id but no Idempotency-Key.</summary>
    private static async Task<IResult> ListRefundsAsync(
        HttpRequest httpRequest,
        IdemPipelineDbContext db,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        if (!TenantContext.TryRead(httpRequest, out var tenantId, out var problem)
            || !TenantContext.TryReadLimit(limit, DefaultListLimit, MaxListLimit, out var take, out problem))
        {
            return problem!;
        }

        var refunds = await db.Refunds
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId)
            .OrderByDescending(r => r.CreatedAt)
            .Take(take)
            .Select(r => new RefundDetails(r.Id, r.ChargeId, r.Amount, r.Currency, r.CreatedAt))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new RefundListResponse(refunds));
    }

    /// <summary>404 both when the refund doesn't exist and when it belongs to another tenant.</summary>
    private static async Task<IResult> GetRefundAsync(
        Guid id,
        HttpRequest httpRequest,
        IdemPipelineDbContext db,
        CancellationToken cancellationToken)
    {
        if (!TenantContext.TryRead(httpRequest, out var tenantId, out var problem))
        {
            return problem!;
        }

        var refund = await db.Refunds
            .AsNoTracking()
            .Where(r => r.Id == id && r.TenantId == tenantId)
            .Select(r => new RefundDetails(r.Id, r.ChargeId, r.Amount, r.Currency, r.CreatedAt))
            .SingleOrDefaultAsync(cancellationToken);

        return refund is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Refund not found",
                detail: "No refund with this id exists for this tenant.")
            : TypedResults.Ok(refund);
    }

    /// <summary>
    /// Runs inside the idempotency middleware's transaction: the Refund and its outbox row commit
    /// together with the idempotency key, or not at all (invariant #3).
    /// </summary>
    private static async Task<IResult> CreateRefundAsync(
        CreateRefundRequest request,
        IdempotencyContext idempotency,
        IdemPipelineDbContext db,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // The charge must exist AND belong to the caller's tenant. One query for both, so a charge that exists
        // under another tenant is indistinguishable from one that doesn't (404, never a hint it exists).
        var charge = await db.Charges
            .AsNoTracking()
            .Where(c => c.Id == request.ChargeId && c.TenantId == idempotency.TenantId)
            .Select(c => new { c.Amount, c.Currency })
            .SingleOrDefaultAsync(cancellationToken);
        if (charge is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Charge not found.",
                detail: "Charge not found.");
        }

        if (request.Amount > charge.Amount)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Refund amount exceeds charge amount.", detail: "Refund amount exceeds charge amount.");
        }

        // Charge.Currency is stored uppercase; Refund uppercases its own, so compare case-insensitively.
        if (!string.Equals(request.Currency, charge.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Currency mismatch.", detail: "Currency mismatch.");
        }

        var now = clock.GetUtcNow();
        var refund = new Refund(idempotency.TenantId, idempotency.Key, request.ChargeId, request.Amount, request.Currency!, now);

        var payload = JsonSerializer.Serialize(
            new RefundCreatedEvent(refund.Id, refund.ChargeId, refund.Amount, refund.Currency, refund.TenantId), PayloadJson);

        // A Refund is its OWN aggregate: AggregateId is the refund's id, not the charge's. Its event stream
        // therefore starts at sequence 1 and is unrelated to the Charge's sequence.
        var outboxMessage = new OutboxMessage(
            AggregateType,
            refund.Id.ToString(),
            sequenceNumber: 1,
            RefundCreatedEventType,
            payload,
            now);

        db.Refunds.Add(refund);
        db.OutboxMessages.Add(outboxMessage);
        await db.SaveChangesAsync(cancellationToken);

        return TypedResults.Created(
            $"/api/refunds/{refund.Id}",
            new RefundResponse(refund.Id, refund.ChargeId, refund.Amount, refund.Currency));
    }

    private static Dictionary<string, string[]> Validate(CreateRefundRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.ChargeId == Guid.Empty)
        {
            errors["chargeId"] = ["ChargeId is required."];
        }

        PaymentValidation.ValidateAmountAndCurrency(request.Amount, request.Currency, errors);
        return errors;
    }
}
