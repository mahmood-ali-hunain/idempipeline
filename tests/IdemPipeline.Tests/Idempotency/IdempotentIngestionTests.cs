using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Api.Charges;
using IdemPipeline.Api.Idempotency;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Infrastructure.Persistence;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdemPipeline.Tests.Idempotency;

public sealed class IdempotentIngestionTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    private const string ChargesPath = "/api/charges";

    [Fact]
    public async Task TenConcurrentIdenticalRequests_OnlyOneCharge()
    {
        var tenant = NewTenant();
        var key = NewKey();
        using var client = fixture.CreateClient();

        // A shared start gate so all 10 requests leave as close to the same instant as possible.
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                return await PostChargeAsync(client, tenant, key, 12.34m, "USD");
            }))
            .ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(requests);

        try
        {
            var statuses = responses.Select(r => r.StatusCode).ToArray();
            Assert.All(statuses, s => Assert.Contains(s, new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict }));

            var created = responses.Where(r => r.StatusCode == HttpStatusCode.Created).ToArray();
            Assert.NotEmpty(created);

            // Every successful answer (fresh 201 or replayed 200) names the same charge.
            var chargeIds = new List<Guid>();
            foreach (var response in responses.Where(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK))
            {
                chargeIds.Add((await ReadChargeAsync(response)).ChargeId);
            }

            var chargeId = Assert.Single(chargeIds.Distinct());

            var charges = await fixture.QueryAsync(db =>
                db.Charges.Where(c => c.TenantId == tenant && c.IdempotencyKey == key).ToListAsync());
            var charge = Assert.Single(charges);
            Assert.Equal(chargeId, charge.Id);

            var tenantChargeIds = await fixture.QueryAsync(db =>
                db.Charges.Where(c => c.TenantId == tenant).Select(c => c.Id.ToString()).ToListAsync());
            var outboxCount = await fixture.QueryAsync(db =>
                db.OutboxMessages.CountAsync(m =>
                    m.AggregateType == ChargeEndpoints.AggregateType && tenantChargeIds.Contains(m.AggregateId)));
            Assert.Equal(1, outboxCount);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task SequentialDuplicate_ReturnsCachedResponse()
    {
        var tenant = NewTenant();
        var key = NewKey();
        using var client = fixture.CreateClient();

        using var first = await PostChargeAsync(client, tenant, key, 50m, "EUR");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstCharge = await ReadChargeAsync(first);

        using var second = await PostChargeAsync(client, tenant, key, 50m, "EUR");
        Assert.True(
            second.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created,
            $"Expected 200 or 201 for a replay, got {(int)second.StatusCode}.");
        Assert.True(second.Headers.TryGetValues(IdempotencyHeaders.Replayed, out var replayed));
        Assert.Equal("true", Assert.Single(replayed));

        var secondCharge = await ReadChargeAsync(second);
        Assert.Equal(firstCharge.ChargeId, secondCharge.ChargeId);
        Assert.Equal(firstCharge.Amount, secondCharge.Amount);
        Assert.Equal(firstCharge.Currency, secondCharge.Currency);

        var chargeCount = await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant));
        Assert.Equal(1, chargeCount);
    }

    [Fact]
    public async Task MissingHeaders_Returns400()
    {
        using var client = fixture.CreateClient();

        using var missingKey = await PostChargeAsync(client, tenant: NewTenant(), key: null, 10m, "USD");
        Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);
        Assert.Equal("application/problem+json", missingKey.Content.Headers.ContentType?.MediaType);

        using var missingTenant = await PostChargeAsync(client, tenant: null, key: NewKey(), 10m, "USD");
        Assert.Equal(HttpStatusCode.BadRequest, missingTenant.StatusCode);
        Assert.Equal("application/problem+json", missingTenant.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task FailedRequest_AllowsRetryWithSameKey()
    {
        var tenant = NewTenant();
        var key = NewKey();
        using var client = fixture.CreateClient();

        using var failed = await PostChargeAsync(client, tenant, key, 7.5m, "GBP", simulateFailure: true);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);

        // The key row, the charge and the outbox row all rolled back together.
        Assert.Equal(0, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
        Assert.Equal(0, await fixture.QueryAsync(db => db.IdempotencyKeys.CountAsync(k => k.TenantId == tenant)));

        using var retried = await PostChargeAsync(client, tenant, key, 7.5m, "GBP");
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);

        Assert.Equal(1, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
    }

    [Fact]
    public async Task DuplicateBlockedBySlowWinner_Returns409WithinLockTimeout()
    {
        var tenant = NewTenant();
        var key = NewKey();
        using var client = fixture.CreateClient();

        // Play a "slow winner": insert the key row in a transaction and keep it open (uncommitted).
        await using var scope = fixture.CreateScope();
        var winnerDb = scope.ServiceProvider.GetRequiredService<IdemPipelineDbContext>();
        await using var winnerTx = await winnerDb.Database.BeginTransactionAsync();
        winnerDb.IdempotencyKeys.Add(new IdempotencyKey(tenant, key, new string('0', 64), DateTimeOffset.UtcNow));
        await winnerDb.SaveChangesAsync();

        try
        {
            // The duplicate can't see the uncommitted row, so it blocks on the unique index until
            // lock_timeout fires.
            var stopwatch = Stopwatch.StartNew();
            using var duplicate = await PostChargeAsync(client, tenant, key, 1m, "USD");
            stopwatch.Stop();

            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.NotNull(duplicate.Headers.RetryAfter);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(IdemPipelineApiFixture.LockTimeoutSeconds + 10),
                $"Duplicate waited {stopwatch.Elapsed}; lock_timeout did not bound the wait.");
        }
        finally
        {
            await winnerTx.RollbackAsync();
        }

        // Nothing leaked from either side: the winner rolled back, the duplicate gave up before writing.
        Assert.Equal(0, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
        Assert.Equal(0, await fixture.QueryAsync(db => db.IdempotencyKeys.CountAsync(k => k.TenantId == tenant)));
    }

    private static async Task<HttpResponseMessage> PostChargeAsync(
        HttpClient client, string? tenant, string? key, decimal amount, string currency, bool simulateFailure = false)
    {
        var path = simulateFailure ? $"{ChargesPath}?simulate-failure=true" : ChargesPath;
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { amount, currency }),
        };

        if (tenant is not null)
        {
            request.Headers.Add(IdempotencyHeaders.TenantId, tenant);
        }

        if (key is not null)
        {
            request.Headers.Add(IdempotencyHeaders.IdempotencyKey, key);
        }

        return await client.SendAsync(request);
    }

    private static async Task<ChargeResponse> ReadChargeAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<ChargeResponse>()
        ?? throw new InvalidOperationException("Response body was empty.");

    private static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    private static string NewKey() => $"key-{Guid.NewGuid():N}";
}
