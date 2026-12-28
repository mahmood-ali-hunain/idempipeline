using Microsoft.Extensions.Options;

namespace IdemPipeline.Api.Security;

public static class AuthPolicies
{
    public const string Tenant = "Tenant";
    public const string Admin = "Admin";

    public static IServiceCollection AddIdemPipelineAuth(this IServiceCollection services)
    {
        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName, null);

        services.AddAuthorizationBuilder()
            .AddPolicy(Tenant, p => p
                .RequireAuthenticatedUser()
                .RequireRole(SecurityRoles.Tenant, SecurityRoles.Admin, SecurityRoles.Dev))
            // The dev role is the X-Tenant-Id fallback principal; it counts as admin only while the fallback is on
            // (Production refuses to start with it on).
            .AddPolicy(Admin, p => p
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx =>
                {
                    var options = ((HttpContext?)ctx.Resource)?.RequestServices.GetService<IOptionsMonitor<SecurityOptions>>()?.CurrentValue;
                    return ctx.User.IsInRole(SecurityRoles.Admin)
                        || (options?.AllowHeaderTenantFallback == true && ctx.User.IsInRole(SecurityRoles.Dev));
                }));
        return services;
    }
}
