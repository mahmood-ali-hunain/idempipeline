using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Sample.Charges;
using IdemPipeline.Sample.Refunds;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Tests.Idempotency;

/// <summary>A refund is only accepted for the caller's own, existing charge, within its amount and currency.</summary>
public sealed class RefundValidationTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task Refund_ForNonexistentCharge_Returns404()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();

        using var response = await TestHttp.PostAsync(client, "/api/refunds", tenant, TestHttp.NewKey(),
            new { chargeId = Guid.NewGuid(), amount = 5m, currency = "USD" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await fixture.QueryAsync(db => db.Refunds.CountAsync(r => r.TenantId == tenant)));
    }

    [Fact]
    public async Task Refund_ForAnotherTenantsCharge_Returns404_AndLooksLikeNonexistent()
    {
        using var client = fixture.CreateClient();
        var owner = TestHttp.NewTenant();
        var other = TestHttp.NewTenant();
        var chargeId = await CreateChargeAsync(client, owner, 50m, "USD");

        using var crossTenant = await TestHttp.PostAsync(client, "/api/refunds", other, TestHttp.NewKey(),
            new { chargeId, amount = 5m, currency = "USD" });
        using var nonexistent = await TestHttp.PostAsync(client, "/api/refunds", other, TestHttp.NewKey(),
            new { chargeId = Guid.NewGuid(), amount = 5m, currency = "USD" });

        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nonexistent.StatusCode);
        // Same body shape: the answer must not reveal that the charge exists for someone else.
        Assert.Equal(Strip(await nonexistent.Content.ReadAsStringAsync()),
            Strip(await crossTenant.Content.ReadAsStringAsync()));
        Assert.Equal(0, await fixture.QueryAsync(db => db.Refunds.CountAsync(r => r.TenantId == other)));
    }

    [Fact]
    public async Task Refund_AmountAboveCharge_Returns422()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var chargeId = await CreateChargeAsync(client, tenant, 10m, "USD");

        using var response = await TestHttp.PostAsync(client, "/api/refunds", tenant, TestHttp.NewKey(),
            new { chargeId, amount = 10.01m, currency = "USD" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("Refund amount exceeds charge amount", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await fixture.QueryAsync(db => db.Refunds.CountAsync(r => r.TenantId == tenant)));
    }

    [Fact]
    public async Task Refund_CurrencyDiffersFromCharge_Returns422()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var chargeId = await CreateChargeAsync(client, tenant, 10m, "USD");

        using var response = await TestHttp.PostAsync(client, "/api/refunds", tenant, TestHttp.NewKey(),
            new { chargeId, amount = 5m, currency = "EUR" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("Currency mismatch", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Refund_ValidChargeAndAmount_Returns201_WithOwnAggregateStartingAtSequence1()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var chargeId = await CreateChargeAsync(client, tenant, 10m, "USD");

        using var response = await TestHttp.PostAsync(client, "/api/refunds", tenant, TestHttp.NewKey(),
            new { chargeId, amount = 10m, currency = "USD" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var refund = await response.Content.ReadFromJsonAsync<RefundResponse>();
        Assert.NotNull(refund);
        Assert.Equal(chargeId, refund.ChargeId);

        // Refund is its own aggregate (AggregateId = refund id), so its sequence is 1, not the charge's.
        var outbox = await fixture.QueryAsync(db => db.OutboxMessages.AsNoTracking()
            .SingleAsync(m => m.AggregateType == RefundEndpoints.AggregateType && m.AggregateId == refund.RefundId.ToString()));
        Assert.Equal(1, outbox.SequenceNumber);
    }

    private static async Task<Guid> CreateChargeAsync(HttpClient client, string tenant, decimal amount, string currency)
    {
        using var response = await TestHttp.PostAsync(client, "/api/charges", tenant, TestHttp.NewKey(), new { amount, currency });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
        return charge!.ChargeId;
    }

    /// <summary>Drops the per-request trace id so two problem bodies can be compared.</summary>
    private static string Strip(string body) =>
        System.Text.RegularExpressions.Regex.Replace(body, "\"traceId\":\"[^\"]*\"", string.Empty);
}
