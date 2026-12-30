using System.Text.RegularExpressions;

namespace IdemPipeline.Security;

/// <summary>Refuses to start in Production with an unsafe configuration.</summary>
public static partial class StartupGuards
{
    // The password in docker-compose.yml / appsettings.Development.json.
    [GeneratedRegex(@"(^|;)\s*Password\s*=\s*idempipeline\s*(;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DevDefaultPassword();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    /// <summary>Throws when an API key entry is malformed (any environment). Names the entry's id only, never its hash.</summary>
    internal static void ValidateApiKeyEntries(SecurityOptions security)
    {
        foreach (var entry in security.ApiKeys)
        {
            if (entry.KeyId.Length == 0 || !Sha256Hex().IsMatch(entry.KeyHash) || entry.TenantId.Length == 0
                || !(string.Equals(entry.Role, SecurityRoles.Tenant, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(entry.Role, SecurityRoles.Admin, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Security:ApiKeys entry '{entry.KeyId}' is invalid: it needs a KeyId, a TenantId, a 64-character SHA-256 hex KeyHash and Role 'tenant' or 'admin'.");
            }
        }
    }

    /// <summary>Throws when the header tenant fallback is on in Production.</summary>
    internal static void ValidateNoHeaderFallbackInProduction(IHostEnvironment environment, SecurityOptions security)
    {
        if (environment.IsProduction() && security.AllowHeaderTenantFallback)
        {
            throw new InvalidOperationException("Security:AllowHeaderTenantFallback must be false in Production.");
        }
    }

    /// <summary>
    /// Throws when <paramref name="security"/> has a malformed API key entry (any environment), or, in Production,
    /// when the configuration is unsafe: header tenant fallback on, no API keys, a missing or development-default
    /// connection string, or any of <paramref name="productionForbiddenSettings"/> (boolean config keys such as
    /// fault-injection flags) set to true.
    /// </summary>
    public static void Validate(
        IHostEnvironment environment,
        IConfiguration configuration,
        SecurityOptions security,
        IEnumerable<string>? productionForbiddenSettings = null)
    {
        ValidateApiKeyEntries(security);

        if (!environment.IsProduction())
        {
            return;
        }

        ValidateNoHeaderFallbackInProduction(environment, security);

        if (security.ApiKeys.Count == 0)
        {
            throw new InvalidOperationException("Security:ApiKeys must contain at least one key in Production.");
        }

        foreach (var setting in productionForbiddenSettings ?? [])
        {
            if (configuration.GetValue<bool>(setting))
            {
                throw new InvalidOperationException($"{setting} must be false in Production.");
            }
        }

        var connectionString = configuration.GetConnectionString(IdemPipelineDefaults.PostgresConnectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:{IdemPipelineDefaults.PostgresConnectionName} must be set in Production (environment variable or secret store).");
        }

        if (DevDefaultPassword().IsMatch(connectionString))
        {
            throw new InvalidOperationException("The Postgres connection string uses the development default password; set a real one in Production.");
        }
    }
}

