using IdemPipeline.Tests.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace IdemPipeline.Tests.Security;

/// <summary>Needs no database: the guards throw before the host is built, so these run without Docker.</summary>
public sealed class StartupGuardTests
{
    [Fact]
    public void Production_WithHeaderFallbackEnabled_FailsToStart()
    {
        // No database needed: the guard throws before the host is built.
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=db.example;Database=app;Username=app;Password=a-real-password");
            builder.UseSetting("Security:AllowHeaderTenantFallback", "true");
            TestKeys.Apply(builder);
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AllowHeaderTenantFallback", Flatten(ex));
    }

    [Fact]
    public void Production_WithoutApiKeys_FailsToStart()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=db.example;Database=app;Username=app;Password=a-real-password");
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ApiKeys", Flatten(ex));
    }

    [Fact]
    public void Production_WithDevDefaultPassword_FailsToStart()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=db.example;Database=idempipeline;Username=idempipeline;Password=idempipeline");
            TestKeys.Apply(builder);
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("default password", Flatten(ex));
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var current = ex; current is not null; current = current.InnerException!)
        {
            parts.Add(current.Message);
            if (current.InnerException is null)
            {
                break;
            }
        }

        return string.Join(" | ", parts);
    }
}
