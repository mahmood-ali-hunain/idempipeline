using IdemPipeline.Sample.Persistence;
using System.Net;
using System.Text.Json;
using IdemPipeline.Health;
using IdemPipeline.Persistence;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdemPipeline.Tests.Health;

/// <summary>Own fixture (own database), so seeded stale rows can't affect other test classes.</summary>
public sealed class HealthCheckTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task Health_Ready_ReturnsHealthy()
    {
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Healthy", body.RootElement.GetProperty("status").GetString());

        var checks = body.RootElement.GetProperty("checks").EnumerateArray().ToList();
        Assert.Contains(checks, c => c.GetProperty("name").GetString() == "postgres" && c.GetProperty("status").GetString() == "Healthy");
        Assert.Contains(checks, c => c.GetProperty("name").GetString() == "outbox_lag" && c.GetProperty("status").GetString() == "Healthy");
    }

    [Fact]
    public async Task Health_Live_ReturnsAliveJson()
    {
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("alive", body.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Health_Ready_WhenOutboxLagHigh_ReturnsDegraded()
    {
        var aggregateIds = Enumerable.Range(0, OutboxLagHealthCheck.DegradedThreshold + 1)
            .Select(_ => Guid.NewGuid().ToString())
            .ToList();

        // Pending rows committed 10 minutes ago that the running dispatcher must NOT drain during the
        // test: NextAttemptAt is pushed into the future before the commit, so they are never due.
        await using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            foreach (var aggregateId in aggregateIds)
            {
                db.OutboxMessages.Add(TestMessages.ChargeCreated(aggregateId, createdAt: DateTimeOffset.UtcNow.AddMinutes(-10)));
            }

            await db.SaveChangesAsync();
            await db.OutboxMessages
                .Where(m => aggregateIds.Contains(m.AggregateId))
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.NextAttemptAt, DateTimeOffset.UtcNow.AddHours(1)));
            await transaction.CommitAsync();
        }

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync("/health/ready");

            // Degraded is still "ready" by status code; the body says Degraded.
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Degraded", body.RootElement.GetProperty("status").GetString());
            var outboxLag = body.RootElement.GetProperty("checks").EnumerateArray()
                .Single(c => c.GetProperty("name").GetString() == "outbox_lag");
            Assert.Equal("Degraded", outboxLag.GetProperty("status").GetString());
            // No exception or description text leaks into the body.
            Assert.False(outboxLag.TryGetProperty("description", out _));
            Assert.False(outboxLag.TryGetProperty("exception", out _));
        }
        finally
        {
            // Leave the shared database healthy for the other test in this class.
            await fixture.ExecuteAsync(db =>
                db.OutboxMessages.Where(m => aggregateIds.Contains(m.AggregateId)).ExecuteDeleteAsync());
        }
    }
}
