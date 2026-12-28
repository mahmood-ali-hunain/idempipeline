using System.Net;
using IdemPipeline.Api.Idempotency;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static IdemPipeline.Tests.Infrastructure.TestHttp;

namespace IdemPipeline.Tests.Idempotency;

public sealed class UncertainStatusTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    private const string ChargesPath = "/api/charges";
    private const string UncertainChargesPath = "/api/charges?simulate-uncertain=true";

    // The request fingerprint covers method, path and body but not the query string, so the
    // "?simulate-uncertain=true" attempt and a plain retry count as the same request.
    private static readonly object ChargeBody = new { amount = 12.34m, currency = "USD" };

    [Fact]
    public async Task Uncertain_BlocksRetryWith409()
    {
        var tenant = NewTenant();
        var key = NewKey();
        using var client = fixture.CreateClient();

        using (var first = await PostAsync(client, UncertainChargesPath, tenant, key, ChargeBody))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
            Assert.Contains("Uncertain outcome", await first.Content.ReadAsStringAsync());
        }

        using (var retry = await PostAsync(client, ChargesPath, tenant, key, ChargeBody))
        {
            Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
            Assert.Contains("Previous attempt uncertain", await retry.Content.ReadAsStringAsync());
        }

        // The key row was committed as Uncertain; the endpoint's local writes were discarded.
        var keyRow = await fixture.QueryAsync(db =>
            db.IdempotencyKeys.AsNoTracking().SingleAsync(k => k.TenantId == tenant && k.Key == key));
        Assert.Equal(IdempotencyStatus.Uncertain, keyRow.Status);
        Assert.NotNull(keyRow.CompletedAt);

        var charges = await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant));
        Assert.Equal(0, charges);
    }

    [Fact]
    public async Task Resolve_Confirmed_AllowsSubsequentSuccess()
    {
        var tenant = NewTenant();
        var key = NewKey();
        using var client = fixture.CreateClient();

        using (var first = await PostAsync(client, UncertainChargesPath, tenant, key, ChargeBody))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        }

        // The resolve call is a POST, so it carries its own Idempotency-Key (invariant #1).
        using (var resolve = await PostAsync(
                   client, $"/api/idempotency/{key}/resolve", tenant, $"resolve-{key}", new { resolution = "confirmed" }))
        {
            Assert.Equal(HttpStatusCode.OK, resolve.StatusCode);
        }

        using (var retry = await PostAsync(client, ChargesPath, tenant, key, ChargeBody))
        {
            // Settled: answered from storage. "confirmed" stores no response body, so the replay has none.
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.True(retry.Headers.TryGetValues(IdempotencyHeaders.Replayed, out var replayed));
            Assert.Equal("true", Assert.Single(replayed));
        }

        var keyRow = await fixture.QueryAsync(db =>
            db.IdempotencyKeys.AsNoTracking().SingleAsync(k => k.TenantId == tenant && k.Key == key));
        Assert.Equal(IdempotencyStatus.Completed, keyRow.Status);
    }
}
