using IdemPipeline.Sample.Notifications;
using IdemPipeline.Sample.Consumers;
using IdemPipeline.Sample.Persistence;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Sample.Charges;
using IdemPipeline.DeadLetter;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Inbox;
using IdemPipeline.Persistence;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdemPipeline.Tests.Chaos;

/// <summary>
/// Failure injection against the full pipeline: HTTP → idempotency → outbox → dispatcher → inbox →
/// ordering → DLQ → replay. Each test asserts the business effect happened exactly once (or not
/// at all), whatever was thrown at it.
/// </summary>
public sealed class ChaosTests(ChaosApiFixture fixture, DeadDispatcherApiFixture deadDispatcher)
    : IClassFixture<ChaosApiFixture>, IClassFixture<DeadDispatcherApiFixture>
{
    private const string ChargesPath = "/api/charges";
    private const string AuditConsumer = SampleAuditConsumer.Name;

    [Fact]
    public async Task Crash_MidTransaction_RollsBackKeyAndEffect()
    {
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();
        using var client = fixture.CreateClient();

        // The endpoint throws after writing the charge and outbox row, inside the open transaction.
        using var crashed = await PostChargeAsync(client, tenant, key, simulateFailure: true);
        Assert.Equal(HttpStatusCode.InternalServerError, crashed.StatusCode);

        Assert.Equal(0, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
        Assert.Equal(0, await fixture.QueryAsync(db => db.IdempotencyKeys.CountAsync(k => k.TenantId == tenant && k.Key == key)));

        using var retried = await PostChargeAsync(client, tenant, key);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        var chargeId = (await ReadChargeAsync(retried)).ChargeId;

        Assert.Equal(1, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
        Assert.Equal(1, await CountOutboxAsync(fixture, chargeId));
    }

    [Fact]
    public async Task ConcurrentDuplicates_OnlyOneEffect_AndOutboxMessage()
    {
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();
        using var client = fixture.CreateClient();

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                return await PostChargeAsync(client, tenant, key);
            }))
            .ToArray();
        startGate.SetResult();
        var responses = await Task.WhenAll(requests);

        try
        {
            Assert.All(responses, r => Assert.NotEqual(HttpStatusCode.InternalServerError, r.StatusCode));
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.Created);

            var charges = await fixture.QueryAsync(db => db.Charges.Where(c => c.TenantId == tenant).ToListAsync());
            var charge = Assert.Single(charges);
            Assert.Equal(1, await CountOutboxAsync(fixture, charge.Id));
            Assert.Equal(1, await fixture.QueryAsync(db => db.IdempotencyKeys.CountAsync(k => k.TenantId == tenant && k.Key == key)));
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
    public async Task WorkerKilledAfterCommit_OutboxStillPublishes()
    {
        var tenant = TestHttp.NewTenant();
        using var client = deadDispatcher.CreateClient();

        // 1. The request commits its charge + outbox row; the dispatcher is dead, so nothing publishes.
        using var created = await PostChargeAsync(client, tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var chargeId = (await ReadChargeAsync(created)).ChargeId;
        var committed = await deadDispatcher.QueryAsync(db => SingleOutboxAsync(db, chargeId));
        Assert.Equal(OutboxStatus.Pending, committed.Status);

        // 2. A worker that died mid-batch: it claimed this row (Processing) and its lease has run out.
        var orphaned = TestMessages.ChargeCreated(tenantId: tenant);
        orphaned.MarkProcessing(leaseUntil: DateTimeOffset.UtcNow.AddSeconds(-1), leaseToken: Guid.NewGuid());
        await deadDispatcher.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(orphaned);
            await db.SaveChangesAsync();
        });

        // 3. A fresh worker starts and picks up both.
        await using var restarted = deadDispatcher.StartFreshDispatcherHost();

        var published = await deadDispatcher.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking()
                .Where(m => m.Id == committed.Id || m.Id == orphaned.Id)
                .Select(m => m.Status)
                .ToListAsync(),
            statuses => statuses.Count == 2 && statuses.All(s => s == OutboxStatus.Dispatched),
            TimeSpan.FromSeconds(15));
        Assert.Equal(2, published.Count);
        Assert.All(published, s => Assert.Equal(OutboxStatus.Dispatched, s));
    }

    [Fact]
    public async Task OutOfOrder_Quarantined_NotApplied()
    {
        var tenant = TestHttp.NewTenant();
        using var client = fixture.CreateClient();

        // seq 1 comes from the real endpoint and flows through the dispatcher.
        using var created = await PostChargeAsync(client, tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var chargeId = (await ReadChargeAsync(created)).ChargeId.ToString();

        var first = await fixture.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.AggregateType == ChargeEndpoints.AggregateType && m.AggregateId == chargeId),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(15));
        Assert.Equal(OutboxStatus.Dispatched, first.Status);

        // seq 3 skips seq 2.
        var third = TestMessages.ChargeCreated(chargeId, sequenceNumber: 3, tenantId: tenant);
        await fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(third);
            await db.SaveChangesAsync();
        });

        var deadLetter = await fixture.WaitForAsync(
            db => db.DeadLetterMessages.AsNoTracking().SingleOrDefaultAsync(d => d.SourceMessageId == third.Id),
            d => d is not null,
            TimeSpan.FromSeconds(15));

        Assert.NotNull(deadLetter);
        Assert.Equal(DeadLetterMessage.InboxSource, deadLetter.SourceType);
        Assert.Equal(DeadLetterMessage.OutOfOrder, deadLetter.ErrorCode);
        Assert.Equal(AuditConsumer, deadLetter.ConsumerName);
        Assert.Equal(tenant, deadLetter.TenantId);

        // Not applied: the consumer's position is still 1, and it has no inbox row for seq 3.
        var lastProcessed = await fixture.QueryAsync(db => db.AggregateSequences
            .Where(s => s.ConsumerName == AuditConsumer && s.AggregateType == ChargeEndpoints.AggregateType && s.AggregateId == chargeId)
            .Select(s => s.LastProcessedSequence)
            .SingleAsync());
        Assert.Equal(1, lastProcessed);
        Assert.Equal(0, await fixture.QueryAsync(db => db.InboxMessages.CountAsync(m => m.MessageId == third.Id)));
    }

    [Fact]
    public async Task Replay_DoesNotDoubleApply()
    {
        var tenant = TestHttp.NewTenant();
        using var client = fixture.CreateClient();

        using var created = await PostChargeAsync(client, tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var chargeId = (await ReadChargeAsync(created)).ChargeId;

        // Let the effect land: dispatched and recorded in the audit consumer's inbox.
        var outbox = await fixture.WaitForAsync(
            db => SingleOutboxAsync(db, chargeId),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(15));
        Assert.Equal(OutboxStatus.Dispatched, outbox.Status);
        Assert.Equal(1, await CountInboxAsync(outbox.Id));

        // Now the DESIGN.md §5 trap: the effect committed, but the failure got recorded anyway, so
        // the message sits in the DLQ looking like it never happened.
        var now = DateTimeOffset.UtcNow;
        var deadLetter = DeadLetterSeed.OutboxDeadLetterFor(outbox, tenant, now);
        await fixture.ExecuteAsync(async db =>
        {
            await db.OutboxMessages.Where(m => m.Id == outbox.Id).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, OutboxStatus.DeadLettered)
                .SetProperty(m => m.DeadLetteredAt, now)
                .SetProperty(m => m.NextAttemptAt, (DateTimeOffset?)null));
            db.DeadLetterMessages.Add(deadLetter);
            await db.SaveChangesAsync();
        });

        using var replay = await TestHttp.PostAsync(client, $"/api/dlq/{deadLetter.Id}/replay", tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        var republished = await fixture.WaitForAsync(
            db => SingleOutboxAsync(db, chargeId),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(15));
        Assert.Equal(OutboxStatus.Dispatched, republished.Status);

        // Republished, but the inbox recognized the original message id: no second effect.
        Assert.Equal(1, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
        Assert.Equal(1, await CountInboxAsync(outbox.Id));

        // And no spurious "stale" quarantine: the duplicate was stopped before the ordering check.
        Assert.Equal(0, await fixture.QueryAsync(db => db.DeadLetterMessages.CountAsync(d =>
            d.SourceMessageId == outbox.Id && d.SourceType == DeadLetterMessage.InboxSource)));
    }

    [Fact]
    public async Task LockTimeout_Returns409_Not500()
    {
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();
        using var client = fixture.CreateClient();

        // The "first POST", frozen mid-transaction: its key row is inserted and never committed.
        // (An open DB transaction is the only way to pause a request deterministically without a
        // test-only hook in the endpoint.)
        await using var scope = fixture.CreateScope();
        var winnerDb = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        await using var winnerTx = await winnerDb.Database.BeginTransactionAsync();
        winnerDb.IdempotencyKeys.Add(new IdempotencyKey(tenant, key, new string('0', 64), DateTimeOffset.UtcNow));
        await winnerDb.SaveChangesAsync();

        HttpResponseMessage[] duplicates;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            duplicates = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => PostChargeAsync(client, tenant, key)));
            stopwatch.Stop();
        }
        finally
        {
            await winnerTx.RollbackAsync();
        }

        try
        {
            Assert.All(duplicates, d =>
            {
                Assert.Equal(HttpStatusCode.Conflict, d.StatusCode);
                Assert.NotNull(d.Headers.RetryAfter);
            });
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(ChaosApiFixture.ChaosLockTimeoutSeconds + 10),
                $"Duplicates waited {stopwatch.Elapsed}; lock_timeout did not bound the wait.");
        }
        finally
        {
            foreach (var duplicate in duplicates)
            {
                duplicate.Dispose();
            }
        }

        // Nothing leaked: once the holder is gone, the same key goes through normally.
        using var retried = await PostChargeAsync(client, tenant, key);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.Equal(1, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
    }

    private static Task<HttpResponseMessage> PostChargeAsync(HttpClient client, string tenant, string key, bool simulateFailure = false) =>
        TestHttp.PostAsync(
            client,
            simulateFailure ? $"{ChargesPath}?simulate-failure=true" : ChargesPath,
            tenant,
            key,
            new { amount = 25.00m, currency = "USD" });

    private static async Task<ChargeResponse> ReadChargeAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<ChargeResponse>()
        ?? throw new InvalidOperationException("Response body was empty.");

    private static Task<OutboxMessage> SingleOutboxAsync(SampleDbContext db, Guid chargeId)
    {
        var aggregateId = chargeId.ToString();
        return db.OutboxMessages.AsNoTracking()
            .SingleAsync(m => m.AggregateType == ChargeEndpoints.AggregateType && m.AggregateId == aggregateId);
    }

    private static Task<int> CountOutboxAsync(IdemPipelineApiFixture f, Guid chargeId)
    {
        var aggregateId = chargeId.ToString();
        return f.QueryAsync(db => db.OutboxMessages.CountAsync(m =>
            m.AggregateType == ChargeEndpoints.AggregateType && m.AggregateId == aggregateId));
    }

    private Task<int> CountInboxAsync(Guid messageId) =>
        // Dedupe is per (ConsumerName, MessageId); NotificationConsumer also records the same message, so scope to the audit consumer.
        fixture.QueryAsync(db => db.InboxMessages.CountAsync(m => m.MessageId == messageId && m.ConsumerName == AuditConsumer));
}
