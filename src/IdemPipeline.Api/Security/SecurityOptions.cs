namespace IdemPipeline.Api.Security;

/// <summary>One accepted API key. Only the SHA-256 hash is configured; the raw key never appears in config.</summary>
public sealed class ApiKeyEntry
{
    public string KeyId { get; set; } = string.Empty;

    /// <summary>SHA-256 of the raw key, hex (see <see cref="ApiKeyHasher.Hash"/>).</summary>
    public string KeyHash { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;

    /// <summary><see cref="SecurityRoles.Tenant"/> or <see cref="SecurityRoles.Admin"/>.</summary>
    public string Role { get; set; } = SecurityRoles.Tenant;
}

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    public List<ApiKeyEntry> ApiKeys { get; set; } = [];

    /// <summary>Dev/Testing only: trust X-Tenant-Id when no X-Api-Key is sent. Startup throws in Production if true.</summary>
    public bool AllowHeaderTenantFallback { get; set; }

    /// <summary>When true, GET /metrics needs an Admin principal.</summary>
    public bool RequireAuthForMetrics { get; set; }
}

public static class SecurityRoles
{
    public const string Tenant = "tenant";
    public const string Admin = "admin";

    /// <summary>The principal built from X-Tenant-Id when the header fallback is on. Never exists in Production.</summary>
    public const string Dev = "dev";
}

public static class SecurityClaims
{
    public const string TenantId = "tenant_id";
    public const string Role = "role";
    public const string KeyId = "key_id";
}
