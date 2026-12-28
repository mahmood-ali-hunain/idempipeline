using System.Net;
using IdemPipeline.Api.Security;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace IdemPipeline.Tests.Security;

/// <summary>Runs against a Production-environment host: real key auth, no header fallback.</summary>
public sealed class ApiKeyAuthTests(ProductionSecurityFixture fixture) : IClassFixture<ProductionSecurityFixture>
{
    [Fact]
    public async Task PostCharge_WithoutApiKey_Returns401()
    {
        using var client = fixture.CreateClient();

        // The old, header-only way of identifying a tenant no longer works.
        using var response = await SecurityHttp.PostChargeAsync(client, apiKey: null, TestKeys.TenantAId, TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostCharge_WithUnknownApiKey_Returns401()
    {
        using var client = fixture.CreateClient();

        using var response = await SecurityHttp.PostChargeAsync(client, "not-a-real-key", TestKeys.TenantAId, TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostCharge_WithValidKey_Returns201_AndTenantComesFromTheKey()
    {
        using var client = fixture.CreateClient();

        // No X-Tenant-Id header at all: the claim supplies the tenant.
        using var response = await SecurityHttp.PostChargeAsync(client, TestKeys.TenantA, tenantHeader: null, TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task PostCharge_ValidKeyWithWrongTenantHeader_Returns403()
    {
        using var client = fixture.CreateClient();

        using var response = await SecurityHttp.PostChargeAsync(client, TestKeys.TenantA, TestKeys.TenantBId, TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DlqReplay_WithTenantKey_Returns403()
    {
        using var client = fixture.CreateClient();

        using var response = await SecurityHttp.SendAsync(
            client, HttpMethod.Post, $"/api/dlq/{Guid.NewGuid()}/replay", TestKeys.TenantA, idempotencyKey: TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DlqReplay_WithAdminKey_IsNotForbidden()
    {
        using var client = fixture.CreateClient();

        // The dead letter doesn't exist, so the endpoint answers 404: authorization itself passed.
        using var response = await SecurityHttp.SendAsync(
            client, HttpMethod.Post, $"/api/dlq/{Guid.NewGuid()}/replay", TestKeys.Admin, idempotencyKey: TestHttp.NewKey());

        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SimulateHooks_InProduction_Return400()
    {
        using var client = fixture.CreateClient();

        using var failure = await SecurityHttp.PostChargeAsync(
            client, TestKeys.TenantA, null, TestHttp.NewKey(), query: "?simulate-failure=true");
        using var uncertain = await SecurityHttp.PostChargeAsync(
            client, TestKeys.TenantA, null, TestHttp.NewKey(), query: "?simulate-uncertain=true");

        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, uncertain.StatusCode);
    }

    [Fact]
    public async Task Health_StaysAnonymous()
    {
        using var client = fixture.CreateClient();

        using var live = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    [Fact]
    public async Task Metrics_InProduction_RequiresAdmin()
    {
        using var client = fixture.CreateClient();

        using var anonymous = await client.GetAsync("/metrics");
        using var tenant = await SecurityHttp.SendAsync(client, HttpMethod.Get, "/metrics", TestKeys.TenantA);
        using var admin = await SecurityHttp.SendAsync(client, HttpMethod.Get, "/metrics", TestKeys.Admin);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, tenant.StatusCode);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
    }

    [Fact]
    public async Task Responses_CarrySecurityHeaders()
    {
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("default-src 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("camera=()", response.Headers.GetValues("Permissions-Policy").Single());
    }
}
