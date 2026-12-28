using System.Net.Http.Json;
using IdemPipeline.Api.Idempotency;
using IdemPipeline.Api.Security;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace IdemPipeline.Tests.Security;

/// <summary>Raw keys exist only in tests; the host is configured with their SHA-256 hashes, like production.</summary>
public static class TestKeys
{
    public const string TenantA = "raw-test-key-tenant-a";
    public const string TenantB = "raw-test-key-tenant-b";
    public const string Admin = "raw-test-key-admin";

    public const string TenantAId = "tenant-a";
    public const string TenantBId = "tenant-b";
    public const string AdminTenantId = "ops";

    public static void Apply(IWebHostBuilder builder)
    {
        (string Id, string Raw, string Tenant, string Role)[] keys =
        [
            ("key-a", TenantA, TenantAId, SecurityRoles.Tenant),
            ("key-b", TenantB, TenantBId, SecurityRoles.Tenant),
            ("key-admin", Admin, AdminTenantId, SecurityRoles.Admin),
        ];

        for (var i = 0; i < keys.Length; i++)
        {
            builder.UseSetting($"Security:ApiKeys:{i}:KeyId", keys[i].Id);
            builder.UseSetting($"Security:ApiKeys:{i}:KeyHash", ApiKeyHasher.Hash(keys[i].Raw));
            builder.UseSetting($"Security:ApiKeys:{i}:TenantId", keys[i].Tenant);
            builder.UseSetting($"Security:ApiKeys:{i}:Role", keys[i].Role);
        }
    }
}

/// <summary>Production environment, real API-key auth, no header fallback, no fault-injection hooks.</summary>
public sealed class ProductionSecurityFixture : IdemPipelineApiFixture
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Security:AllowHeaderTenantFallback", "false");
        builder.UseSetting("FaultInjection:AllowSimulatedFailure", "false");
        builder.UseSetting("FaultInjection:AllowSimulatedUncertainty", "false");
        TestKeys.Apply(builder);
    }
}

/// <summary>Testing environment with a tiny tenant-write bucket (2 burst, refills once a minute).</summary>
public sealed class RateLimitFixture : IdemPipelineApiFixture
{
    public const int Burst = 2;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("RateLimiting:TenantWriteBurst", Burst.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("RateLimiting:TenantWriteTokensPerMinute", "1");
    }
}

public static class SecurityHttp
{
    /// <summary>Sends a request with an optional API key, tenant header, idempotency key and JSON body.</summary>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string? apiKey, string? tenantHeader = null,
        string? idempotencyKey = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body),
        };

        if (apiKey is not null)
        {
            request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        }

        if (tenantHeader is not null)
        {
            request.Headers.Add(IdempotencyHeaders.TenantId, tenantHeader);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add(IdempotencyHeaders.IdempotencyKey, idempotencyKey);
        }

        return await client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> PostChargeAsync(
        HttpClient client, string? apiKey, string? tenantHeader, string? key, object? body = null, string query = "") =>
        SendAsync(client, HttpMethod.Post, "/api/charges" + query, apiKey, tenantHeader, key, body ?? new { amount = 10m, currency = "USD" });
}

/// <summary>Real API-key auth (no header fallback) with a tiny per-IP budget, to prove failed auth is throttled.</summary>
public sealed class BadKeyFloodFixture : IdemPipelineApiFixture
{
    public const int PerIpPerMinute = 5;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Security:AllowHeaderTenantFallback", "false");
        builder.UseSetting("RateLimiting:GlobalPerIpPerMinute", PerIpPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
        TestKeys.Apply(builder);
    }
}
