using System.Net;
using IdemPipeline.Sample.Persistence;
using IdemPipeline.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Tests.Library;

/// <summary>
/// Safe-by-default checks for a package consumer. No database or Docker: every request is rejected before
/// any handler (and so any DbContext) runs.
/// </summary>
public sealed class SecureDefaultsTests
{
    private static WebApplication BuildHost(string environment, Action<IServiceCollection> configureServices, Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        configureServices(builder.Services);

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        map?.Invoke(app);
        return app;
    }

    [Fact]
    public void AdminEndpointOptions_DefaultToTheLibraryPolicies_NeverEmpty()
    {
        var options = new AdminEndpointOptions();

        Assert.Equal(AuthPolicies.Admin, options.RequireAuthorizationPolicy);
        Assert.Equal(AuthPolicies.Tenant, options.TenantAuthorizationPolicy);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void MapAdminEndpoints_WithEmptyPolicy_Throws_InsteadOfGoingAnonymous(string policy)
    {
        using var app = BuildHost("Production", s => s.AddIdemPipelineSecurity());

        Assert.Throws<InvalidOperationException>(() =>
            app.MapIdemPipelineAdminEndpoints(o => o.RequireAuthorizationPolicy = policy));
        Assert.Throws<InvalidOperationException>(() =>
            app.MapIdemPipelineAdminEndpoints(o => o.TenantAuthorizationPolicy = policy));
    }

    [Theory]
    [InlineData("GET", "/api/audit")]
    [InlineData("GET", "/api/outbox/stuck")]
    [InlineData("GET", "/api/dlq")]
    [InlineData("POST", "/api/dlq/00000000-0000-0000-0000-000000000001/replay")]
    [InlineData("POST", "/api/idempotency/some-key/resolve")]
    public async Task MapAdminEndpoints_WithNoConfiguration_IsNeverAnonymous(string method, string path)
    {
        // Exactly what a consumer writes: no options at all.
        using var app = BuildHost("Production", s =>
        {
            s.AddIdemPipelineSecurity();
            // Registered so parameter binding resolves; the connection is never opened (requests stop at authorization).
            s.AddDbContext<SampleDbContext>(o => o.UseNpgsql("Host=unused;Database=unused"));
            s.AddIdemPipeline<SampleDbContext>();
        }, a => a.MapIdemPipelineAdminEndpoints());
        await app.StartAsync();

        var response = await app.GetTestClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await app.StopAsync();
    }

    [Fact]
    public async Task AddIdemPipelineSecurity_HeaderTenantFallback_InProduction_FailsHostStartup()
    {
        using var app = BuildHost("Production", s => s.AddIdemPipelineSecurity(o => o.AllowHeaderTenantFallback = true));

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => app.StartAsync());

        Assert.Contains("AllowHeaderTenantFallback", ex.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task AddIdemPipelineSecurity_HeaderTenantFallback_OutsideProduction_StillStarts(string environment)
    {
        using var app = BuildHost(environment, s => s.AddIdemPipelineSecurity(o => o.AllowHeaderTenantFallback = true));

        await app.StartAsync();
        await app.StopAsync();
    }

    [Fact]
    public async Task AddIdemPipelineSecurity_MalformedKeyEntry_FailsHostStartup_WithoutLeakingTheHash()
    {
        using var app = BuildHost("Development", s => s.AddIdemPipelineSecurity(o =>
            o.ApiKeys.Add(new ApiKeyEntry { KeyId = "bad", KeyHash = "not-a-sha256", TenantId = "t", Role = SecurityRoles.Tenant })));

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => app.StartAsync());

        Assert.Contains("'bad'", ex.Message);
        Assert.DoesNotContain("not-a-sha256", ex.Message);
    }

    [Fact]
    public async Task AddIdemPipelineSecurity_DefaultOptions_HeaderFallbackIsOff()
    {
        using var app = BuildHost("Production", s => s.AddIdemPipelineSecurity());
        await app.StartAsync();

        Assert.False(app.Services.GetRequiredService<IOptions<SecurityOptions>>().Value.AllowHeaderTenantFallback);
        await app.StopAsync();
    }
}
