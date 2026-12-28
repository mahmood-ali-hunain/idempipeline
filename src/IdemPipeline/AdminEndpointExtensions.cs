using IdemPipeline.Audit;
using IdemPipeline.DeadLetter;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Security;

namespace IdemPipeline;

/// <summary>Which operational endpoints <see cref="AdminEndpointExtensions.MapIdemPipelineAdminEndpoints"/> maps, and how they are protected.</summary>
public sealed class AdminEndpointOptions
{
    /// <summary>
    /// Authorization policy for the operator endpoints (DLQ replay, outbox stuck, audit log). Defaults to the
    /// library's "Admin" policy (see <c>AddIdemPipelineSecurity</c>). Never empty: these endpoints are never anonymous.
    /// </summary>
    public string RequireAuthorizationPolicy { get; set; } = AuthPolicies.Admin;

    /// <summary>Policy for the tenant-scoped endpoints (DLQ list, uncertain-key resolve). Defaults to the library's "Tenant" policy.</summary>
    public string TenantAuthorizationPolicy { get; set; } = AuthPolicies.Tenant;

    /// <summary>GET /api/dlq and POST /api/dlq/{id}/replay.</summary>
    public bool IncludeDlqEndpoints { get; set; } = true;

    /// <summary>POST /api/idempotency/{key}/resolve.</summary>
    public bool IncludeUncertainResolveEndpoint { get; set; } = true;

    /// <summary>GET /api/outbox/stuck.</summary>
    public bool IncludeOutboxStuckEndpoint { get; set; } = true;

    /// <summary>GET /api/audit.</summary>
    public bool IncludeAuditEndpoint { get; set; } = true;

    /// <summary>
    /// Attach the "admin" / "tenant-write" rate-limit policies (registered by <c>AddIdemPipelineRateLimiting</c>).
    /// Turn off only if the app does not use the rate limiter or registers its own policies.
    /// </summary>
    public bool UseRateLimiting { get; set; } = true;

    internal void ApplyAdminRateLimit(RouteHandlerBuilder endpoint)
    {
        if (UseRateLimiting)
        {
            endpoint.RequireRateLimiting(RateLimitPolicies.Admin);
        }
    }

    internal void ApplyTenantWriteRateLimit(RouteHandlerBuilder endpoint)
    {
        if (UseRateLimiting)
        {
            endpoint.RequireRateLimiting(RateLimitPolicies.TenantWrite);
        }
    }
}

public static class AdminEndpointExtensions
{
    /// <summary>
    /// Maps the operational endpoints: DLQ list/replay, uncertain-key resolution, outbox stuck view and audit log.
    /// All of them require authorization; nothing is anonymous.
    /// </summary>
    public static IEndpointRouteBuilder MapIdemPipelineAdminEndpoints(
        this IEndpointRouteBuilder app, Action<AdminEndpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = new AdminEndpointOptions();
        configure?.Invoke(options);

        if (string.IsNullOrWhiteSpace(options.RequireAuthorizationPolicy) || string.IsNullOrWhiteSpace(options.TenantAuthorizationPolicy))
        {
            throw new InvalidOperationException("AdminEndpointOptions policies must not be empty: admin endpoints are never anonymous.");
        }

        if (options.IncludeDlqEndpoints)
        {
            DlqEndpoints.MapDlqEndpoints(app, options);
        }

        if (options.IncludeUncertainResolveEndpoint)
        {
            IdempotencyResolveEndpoints.MapIdempotencyResolveEndpoints(app, options);
        }

        if (options.IncludeOutboxStuckEndpoint)
        {
            OutboxEndpoints.MapOutboxEndpoints(app, options);
        }

        if (options.IncludeAuditEndpoint)
        {
            AuditEndpoints.MapAuditEndpoints(app, options);
        }

        return app;
    }
}
