using Microsoft.Extensions.Options;

namespace IdemPipeline.Security;

/// <summary>Resolves the tenant of the current request. Register your own to take it from a subdomain, a JWT claim, etc.</summary>
public interface ITenantProvider
{
    /// <summary>The tenant id of the request, or null when there is none (the caller answers 401/400).</summary>
    string? GetTenantId(HttpContext context);
}

/// <summary>
/// Default provider: the principal's <c>tenant_id</c> claim. Only if the claim is missing AND
/// <see cref="SecurityOptions.AllowHeaderTenantFallback"/> is on (Development/Testing; Production refuses to start
/// with it) does it read the <c>X-Tenant-Id</c> header. Otherwise null.
/// </summary>
public sealed class ClaimsTenantProvider(IOptionsMonitor<SecurityOptions> security) : ITenantProvider
{
    public string? GetTenantId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var claim = context.User.FindFirst(SecurityClaims.TenantId)?.Value?.Trim();
        if (!string.IsNullOrEmpty(claim))
        {
            return claim;
        }

        if (security.CurrentValue.AllowHeaderTenantFallback && context.User.Identity?.IsAuthenticated == true)
        {
            var header = context.Request.Headers[Idempotency.IdempotencyHeaders.TenantId].ToString().Trim();
            return header.Length > 0 ? header : null;
        }

        return null;
    }
}

