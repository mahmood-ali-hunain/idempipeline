using System.Text.RegularExpressions;
using IdemPipeline.Api.Charges;
using IdemPipeline.Infrastructure;

namespace IdemPipeline.Api.Security;

/// <summary>Refuses to start in Production with an unsafe configuration.</summary>
public static partial class StartupGuards
{
    // The password in docker-compose.yml / appsettings.Development.json.
    [GeneratedRegex(@"(^|;)\s*Password\s*=\s*idempipeline\s*(;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DevDefaultPassword();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    public static void Validate(IHostEnvironment environment, IConfiguration configuration, SecurityOptions security)
    {
        foreach (var entry in security.ApiKeys)
        {
            if (entry.KeyId.Length == 0 || !Sha256Hex().IsMatch(entry.KeyHash) || entry.TenantId.Length == 0
                || !(string.Equals(entry.Role, SecurityRoles.Tenant, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(entry.Role, SecurityRoles.Admin, StringComparison.OrdinalIgnoreCase)))
            {
                // Message names the entry's id only, never its hash.
                throw new InvalidOperationException(
                    $"Security:ApiKeys entry '{entry.KeyId}' is invalid: it needs a KeyId, a TenantId, a 64-character SHA-256 hex KeyHash and Role 'tenant' or 'admin'.");
            }
        }

        if (!environment.IsProduction())
        {
            return;
        }

        if (security.AllowHeaderTenantFallback)
        {
            throw new InvalidOperationException("Security:AllowHeaderTenantFallback must be false in Production.");
        }

        if (security.ApiKeys.Count == 0)
        {
            throw new InvalidOperationException("Security:ApiKeys must contain at least one key in Production.");
        }

        if (configuration.GetValue<bool>(ChargeEndpoints.AllowSimulatedFailureSetting))
        {
            throw new InvalidOperationException($"{ChargeEndpoints.AllowSimulatedFailureSetting} must be false in Production.");
        }

        if (configuration.GetValue<bool>(ChargeEndpoints.AllowSimulatedUncertaintySetting))
        {
            throw new InvalidOperationException($"{ChargeEndpoints.AllowSimulatedUncertaintySetting} must be false in Production.");
        }

        var connectionString = configuration.GetConnectionString(DependencyInjection.PostgresConnectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:{DependencyInjection.PostgresConnectionName} must be set in Production (environment variable or secret store).");
        }

        if (DevDefaultPassword().IsMatch(connectionString))
        {
            throw new InvalidOperationException("The Postgres connection string uses the development default password; set a real one in Production.");
        }
    }
}
