using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Sample.Charges;
using IdemPipeline.Tests.Infrastructure;

namespace IdemPipeline.Tests.Security;

public sealed class TenantIsolationTests(ProductionSecurityFixture fixture) : IClassFixture<ProductionSecurityFixture>
{
    [Fact]
    public async Task TenantA_CannotSeeTenantB_Charges()
    {
        using var client = fixture.CreateClient();
        using var created = await SecurityHttp.PostChargeAsync(client, TestKeys.TenantB, null, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var chargeB = await created.Content.ReadFromJsonAsync<ChargeResponse>();
        Assert.NotNull(chargeB);

        using var listA = await SecurityHttp.SendAsync(client, HttpMethod.Get, "/api/charges", TestKeys.TenantA);
        Assert.Equal(HttpStatusCode.OK, listA.StatusCode);
        var body = await listA.Content.ReadFromJsonAsync<ChargeListResponse>();
        Assert.NotNull(body);
        Assert.DoesNotContain(body.Charges, c => c.ChargeId == chargeB.ChargeId);

        using var listB = await SecurityHttp.SendAsync(client, HttpMethod.Get, "/api/charges", TestKeys.TenantB);
        var bodyB = await listB.Content.ReadFromJsonAsync<ChargeListResponse>();
        Assert.NotNull(bodyB);
        Assert.Contains(bodyB.Charges, c => c.ChargeId == chargeB.ChargeId);
    }

    [Fact]
    public async Task TenantA_RequestingTenantB_ChargeById_Returns404()
    {
        using var client = fixture.CreateClient();
        using var created = await SecurityHttp.PostChargeAsync(client, TestKeys.TenantB, null, TestHttp.NewKey());
        var chargeB = await created.Content.ReadFromJsonAsync<ChargeResponse>();
        Assert.NotNull(chargeB);

        using var asA = await SecurityHttp.SendAsync(client, HttpMethod.Get, $"/api/charges/{chargeB.ChargeId}", TestKeys.TenantA);
        using var asB = await SecurityHttp.SendAsync(client, HttpMethod.Get, $"/api/charges/{chargeB.ChargeId}", TestKeys.TenantB);

        Assert.Equal(HttpStatusCode.NotFound, asA.StatusCode);
        Assert.Equal(HttpStatusCode.OK, asB.StatusCode);
    }

    [Fact]
    public async Task TenantA_SpoofingTenantBHeader_IsRejected_NotServed()
    {
        using var client = fixture.CreateClient();

        using var response = await SecurityHttp.SendAsync(
            client, HttpMethod.Get, "/api/charges", TestKeys.TenantA, tenantHeader: TestKeys.TenantBId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/outbox/stuck")]
    [InlineData("/api/audit")]
    public async Task TenantKey_OnAdminEndpoint_Returns403(string path)
    {
        using var client = fixture.CreateClient();

        using var tenant = await SecurityHttp.SendAsync(client, HttpMethod.Get, path, TestKeys.TenantA);
        using var admin = await SecurityHttp.SendAsync(client, HttpMethod.Get, path, TestKeys.Admin);

        Assert.Equal(HttpStatusCode.Forbidden, tenant.StatusCode);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
    }
}
