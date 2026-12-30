using Microsoft.Extensions.Options;

namespace IdemPipeline.Security;

/// <summary>
/// Runs at host start (<c>ValidateOnStart</c>) for everyone who calls <c>AddIdemPipelineSecurity</c>, so the
/// library itself refuses an unsafe security configuration, not only the sample's Program.cs:
/// a malformed API key entry (any environment) or <see cref="SecurityOptions.AllowHeaderTenantFallback"/> in Production.
/// </summary>
internal sealed class SecurityOptionsValidator(IHostEnvironment environment) : IValidateOptions<SecurityOptions>
{
    public ValidateOptionsResult Validate(string? name, SecurityOptions options)
    {
        try
        {
            StartupGuards.ValidateApiKeyEntries(options);
            StartupGuards.ValidateNoHeaderFallbackInProduction(environment, options);
            return ValidateOptionsResult.Success;
        }
        catch (InvalidOperationException ex)
        {
            return ValidateOptionsResult.Fail(ex.Message);
        }
    }
}
