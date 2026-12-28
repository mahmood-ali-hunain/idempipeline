using System.Text.Json;
using IdemPipeline.Api.Idempotency;
using IdemPipeline.Api.Security;
using IdemPipeline.Domain.Charges;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Api.Charges;

public static class ChargeEndpoints
{
    public const string AggregateType = "Charge";
    public const string ChargeCreatedEventType = "ChargeCreated";

    /// <summary>Enables the ?simulate-failure=true fault-injection hook. Off unless set; startup throws if on in Production.</summary>
    public const string AllowSimulatedFailureSetting = "FaultInjection:AllowSimulatedFailure";

    /// <summary>Enables the ?simulate-uncertain=true fault-injection hook. Off unless set; startup throws if on in Production.</summary>
    public const string AllowSimulatedUncertaintySetting = "FaultInjection:AllowSimulatedUncertainty";

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapChargeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/charges", CreateChargeAsync).RequireAuthorization(AuthPolicies.Tenant).RequireRateLimiting(RateLimitPolicies.TenantWrite);
        app.MapGet("/api/charges", ListChargesAsync).RequireAuthorization(AuthPolicies.Tenant);
        app.MapGet("/api/charges/{id:guid}", GetChargeAsync).RequireAuthorization(AuthPolicies.Tenant);
        return app;
    }

    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    /// <summary>The tenant's charges, newest first. Reads need X-Tenant-Id but no Idempotency-Key.</summary>
    private static async Task<IResult> ListChargesAsync(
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

        var charges = await db.Charges
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .OrderByDescending(c => c.CreatedAt)
            .Take(take)
            .Select(c => new ChargeDetails(c.Id, c.Amount, c.Currency, c.CreatedAt))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new ChargeListResponse(charges));
    }

    /// <summary>404 both when the charge doesn't exist and when it belongs to another tenant.</summary>
    private static async Task<IResult> GetChargeAsync(
        Guid id,
        HttpRequest httpRequest,
        IdemPipelineDbContext db,
        CancellationToken cancellationToken)
    {
        if (!TenantContext.TryRead(httpRequest, out var tenantId, out var problem))
        {
            return problem!;
        }

        var charge = await db.Charges
            .AsNoTracking()
            .Where(c => c.Id == id && c.TenantId == tenantId)
            .Select(c => new ChargeDetails(c.Id, c.Amount, c.Currency, c.CreatedAt))
            .SingleOrDefaultAsync(cancellationToken);

        return charge is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Charge not found",
                detail: "No charge with this id exists for this tenant.")
            : TypedResults.Ok(charge);
    }

    /// <summary>
    /// Runs inside the idempotency middleware's transaction: the Charge and its outbox row commit
    /// together with the idempotency key, or not at all.
    /// </summary>
    private static async Task<IResult> CreateChargeAsync(
        CreateChargeRequest request,
        IdempotencyContext idempotency,
        IdemPipelineDbContext db,
        TimeProvider clock,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        [FromQuery(Name = "simulate-failure")] bool? simulateFailure,
        [FromQuery(Name = "simulate-uncertain")] bool? simulateUncertain,
        CancellationToken cancellationToken)
    {
        // Fault-injection hooks for chaos/integration tests: Development/Testing only, and only with the config flag on. Anywhere else: 400.
        var hooksAllowed = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var failureAllowed = hooksAllowed && configuration.GetValue<bool>(AllowSimulatedFailureSetting);
        var uncertaintyAllowed = hooksAllowed && configuration.GetValue<bool>(AllowSimulatedUncertaintySetting);
        if ((simulateFailure == true && !failureAllowed) || (simulateUncertain == true && !uncertaintyAllowed))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Fault injection disabled",
                detail: "The simulate-* query parameters are not available in this environment.");
        }

        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var now = clock.GetUtcNow();
        var charge = new Charge(idempotency.TenantId, idempotency.Key, request.Amount, request.Currency!, now);

        var payload = JsonSerializer.Serialize(
            new ChargeCreatedEvent(charge.Id, charge.TenantId, charge.Amount, charge.Currency), PayloadJson);
        var outboxMessage = new OutboxMessage(
            AggregateType,
            charge.Id.ToString(),
            sequenceNumber: 1,
            ChargeCreatedEventType,
            payload,
            now);

        db.Charges.Add(charge);
        db.OutboxMessages.Add(outboxMessage);
        await db.SaveChangesAsync(cancellationToken);

        if (simulateFailure == true)
        {
            // Rows are written (inside the open transaction) but not committed: the middleware must roll them back.
            throw new InvalidOperationException("Simulated failure after inserting the charge.");
        }

        if (simulateUncertain == true)
        {
            // Stands in for "the payment provider call timed out": the middleware discards the local rows,
            // marks the key Uncertain and commits only that.
            throw new UncertainOutcomeException("Simulated uncertain outcome after inserting the charge.");
        }

        return TypedResults.Created(
            $"/api/charges/{charge.Id}",
            new ChargeResponse(charge.Id, charge.Amount, charge.Currency));
    }

    private static Dictionary<string, string[]> Validate(CreateChargeRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        PaymentValidation.ValidateAmountAndCurrency(request.Amount, request.Currency, errors);
        return errors;
    }
}
