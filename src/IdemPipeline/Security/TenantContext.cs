using IdemPipeline.Idempotency;

namespace IdemPipeline.Security;

/// <summary>
/// The tenant of the current request, resolved by the registered <see cref="ITenantProvider"/> (by default the principal's <c>tenant_id</c> claim),
/// never trusted from a header. An <c>X-Tenant-Id</c> header is only a cross-check: if present and different
/// from the claim, the request is rejected with 403 (header spoofing attempt or client mix-up).
/// </summary>
public static class TenantContext
{
    public static bool TryRead(HttpRequest request, out string tenantId, out IResult? problem) =>
        TryRead(request.HttpContext, out tenantId, out problem);

    public static bool TryRead(HttpContext context, out string tenantId, out IResult? problem)
    {
        var provider = context.RequestServices.GetService<ITenantProvider>()
            ?? throw new InvalidOperationException(
                "No ITenantProvider is registered. Call services.AddIdemPipeline<TDbContext>() or register your own ITenantProvider.");
        tenantId = provider.GetTenantId(context)?.Trim() ?? string.Empty;

        // A custom provider may identify the tenant without ASP.NET authentication; the default one cannot
        // (no claim, no header fallback), so an anonymous caller still ends up here with 401.
        if (tenantId.Length == 0 && context.User.Identity?.IsAuthenticated != true)
        {
            problem = TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Authentication required",
                detail: $"A valid '{ApiKeyAuthenticationHandler.HeaderName}' header is required.");
            return false;
        }

        if (tenantId.Length == 0)
        {
            // Authenticated but without a tenant. In the Dev/Testing header fallback that means X-Tenant-Id was missing.
            var isFallback = context.User.IsInRole(SecurityRoles.Dev);
            problem = isFallback
                ? TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Missing or invalid tenant header",
                    detail: $"The '{IdempotencyHeaders.TenantId}' header is required.")
                : TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "No tenant",
                    detail: "The authenticated principal has no tenant.");
            return false;
        }

        if (tenantId.Length > IdempotencyKey.MaxTenantIdLength)
        {
            problem = TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Missing or invalid tenant header",
                detail: $"The tenant id must be at most {IdempotencyKey.MaxTenantIdLength} characters.");
            return false;
        }

        var header = context.Request.Headers[IdempotencyHeaders.TenantId].ToString().Trim();
        if (header.Length > 0 && !string.Equals(header, tenantId, StringComparison.Ordinal))
        {
            problem = TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Tenant mismatch",
                detail: $"The '{IdempotencyHeaders.TenantId}' header does not match the tenant of the authenticated API key.");
            return false;
        }

        problem = null;
        return true;
    }

    /// <summary>Validates an optional ?limit= (default <paramref name="defaultLimit"/>, 1..<paramref name="maxLimit"/>).</summary>
    public static bool TryReadLimit(int? limit, int defaultLimit, int maxLimit, out int value, out IResult? problem)
    {
        value = limit ?? defaultLimit;
        problem = value >= 1 && value <= maxLimit
            ? null
            : TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["limit"] = [$"limit must be between 1 and {maxLimit}."],
            });
        return problem is null;
    }
}

