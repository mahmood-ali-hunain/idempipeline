using System.Security.Claims;
using System.Text.Encodings.Web;
using IdemPipeline.Api.Idempotency;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Api.Security;

/// <summary>
/// Authenticates X-Api-Key against configured SHA-256 hashes and turns the match into claims
/// (tenant_id, role, key_id). Neither the raw key nor its hash is ever logged.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IOptionsMonitor<SecurityOptions> security)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string FallbackKeyId = "fallback";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var options = security.CurrentValue;
        var presented = Request.Headers[HeaderName].ToString().Trim();

        if (presented.Length == 0)
        {
            if (!options.AllowHeaderTenantFallback)
            {
                // No principal: protected endpoints answer 401 via the challenge, anonymous ones (health) still work.
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            // Dev/Testing only. The tenant may be empty; the idempotency middleware / endpoints then answer 400
            // ("X-Tenant-Id required"), as they did before authentication existed.
            var headerTenant = Request.Headers[IdempotencyHeaders.TenantId].ToString().Trim();
            return Task.FromResult(Success(headerTenant, SecurityRoles.Dev, FallbackKeyId));
        }

        // Compare against every entry (no early exit) so timing doesn't reveal which entry matched.
        ApiKeyEntry? match = null;
        foreach (var entry in options.ApiKeys)
        {
            if (entry.KeyHash.Length > 0 && ApiKeyHasher.Verify(presented, entry.KeyHash))
            {
                match ??= entry;
            }
        }

        if (match is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        return Task.FromResult(Success(match.TenantId, match.Role.Trim().ToLowerInvariant(), match.KeyId));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = SchemeName;
        await Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Authentication required",
                detail: $"A valid '{HeaderName}' header is required.")
            .ExecuteAsync(Context);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        await Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Forbidden",
                detail: "This API key is not allowed to perform this operation.")
            .ExecuteAsync(Context);
    }

    private AuthenticateResult Success(string tenantId, string role, string keyId)
    {
        var claims = new List<Claim>
        {
            new(SecurityClaims.Role, role),
            new(SecurityClaims.KeyId, keyId),
        };
        if (tenantId.Length > 0)
        {
            claims.Add(new Claim(SecurityClaims.TenantId, tenantId));
        }

        var identity = new ClaimsIdentity(claims, SchemeName, nameType: SecurityClaims.KeyId, roleType: SecurityClaims.Role);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
