using System.Net;
using IdemPipeline.Tests.Infrastructure;

namespace IdemPipeline.Tests.Security;

public sealed class InputValidationTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Theory]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("quote'")]
    [InlineData("slash/slash")]
    [InlineData("ünïcode")]
    public async Task IdempotencyKey_WithIllegalCharacters_Returns400(string key)
    {
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(client, "/api/charges", TestHttp.NewTenant(), key, new { amount = 5m, currency = "USD" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task IdempotencyKey_Over128Characters_Returns400_And_128Works()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();

        using var tooLong = await TestHttp.PostAsync(client, "/api/charges", tenant, new string('k', 129), new { amount = 5m, currency = "USD" });
        using var maxLength = await TestHttp.PostAsync(client, "/api/charges", tenant, new string('k', 128), new { amount = 5m, currency = "USD" });

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.Created, maxLength.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_000_000.01)]
    [InlineData(5_000_000)]
    public async Task Charge_WithOutOfRangeAmount_Returns400(double amount)
    {
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(
            client, "/api/charges", TestHttp.NewTenant(), TestHttp.NewKey(), new { amount = (decimal)amount, currency = "USD" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Charge_WithMaximumAmount_IsAccepted()
    {
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(
            client, "/api/charges", TestHttp.NewTenant(), TestHttp.NewKey(), new { amount = 1_000_000m, currency = "USD" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("usd")]
    [InlineData("Usd")]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("U5D")]
    [InlineData("")]
    public async Task Charge_WithBadCurrency_Returns400(string currency)
    {
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(
            client, "/api/charges", TestHttp.NewTenant(), TestHttp.NewKey(), new { amount = 5m, currency });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Refund_WithEmptyChargeId_Returns400()
    {
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(
            client, "/api/refunds", TestHttp.NewTenant(), TestHttp.NewKey(), new { chargeId = Guid.Empty, amount = 5m, currency = "USD" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Refund_WithBadAmountOrCurrency_Returns400()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();

        using var amount = await TestHttp.PostAsync(client, "/api/refunds", tenant, TestHttp.NewKey(),
            new { chargeId = Guid.NewGuid(), amount = 1_000_001m, currency = "USD" });
        using var currency = await TestHttp.PostAsync(client, "/api/refunds", tenant, TestHttp.NewKey(),
            new { chargeId = Guid.NewGuid(), amount = 5m, currency = "eur" });

        Assert.Equal(HttpStatusCode.BadRequest, amount.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, currency.StatusCode);
    }

    [Fact]
    public async Task InvalidRequest_DoesNotConsumeTheIdempotencyKey()
    {
        using var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();

        using var bad = await TestHttp.PostAsync(client, "/api/charges", tenant, key, new { amount = 0m, currency = "USD" });
        using var good = await TestHttp.PostAsync(client, "/api/charges", tenant, key, new { amount = 5m, currency = "USD" });

        // 400 is non-2xx, so the middleware rolled the key row back; the corrected request is a fresh one (201, not a 422).
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.Created, good.StatusCode);
    }
}
