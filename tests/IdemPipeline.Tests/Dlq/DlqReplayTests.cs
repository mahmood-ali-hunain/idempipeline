using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Api.Dlq;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Tests.Dlq;

public sealed class DlqReplayTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task Replay_OutboxDeadLetter_RepublishesMessage()
    {
        var tenant = TestHttp.NewTenant();
        var (outbox, deadLetter) = await DeadLetterSeed.DeadLetteredOutboxMessageAsync(fixture, tenant);
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(client, ReplayPath(deadLetter.Id), tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<DlqReplayResponse>();
        Assert.NotNull(body);
        Assert.True(body.Replayed);
        Assert.Equal(deadLetter.Id, body.Id);

        // Reset to Pending with a fresh retry budget. The running dispatcher may already have picked
        // it up again, so Processing/Dispatched are fine too; DeadLettered is not.
        var afterReplay = await fixture.QueryAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == outbox.Id));
        Assert.Contains(afterReplay.Status, new[] { OutboxStatus.Pending, OutboxStatus.Processing, OutboxStatus.Dispatched });
        Assert.Equal(0, afterReplay.Attempts);

        var storedDeadLetter = await fixture.QueryAsync(db => db.DeadLetterMessages.AsNoTracking().SingleAsync(d => d.Id == deadLetter.Id));
        Assert.NotNull(storedDeadLetter.ReplayedAt);

        // Republished through the normal dispatcher path.
        var republished = await fixture.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == outbox.Id),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(10));
        Assert.Equal(OutboxStatus.Dispatched, republished.Status);
    }

    [Fact]
    public async Task Replay_AlreadyReplayed_Returns404()
    {
        var tenant = TestHttp.NewTenant();
        var (_, deadLetter) = await DeadLetterSeed.DeadLetteredOutboxMessageAsync(fixture, tenant);
        using var client = fixture.CreateClient();

        using var first = await TestHttp.PostAsync(client, ReplayPath(deadLetter.Id), tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // A NEW idempotency key: the same key would just get the stored 200 back.
        using var second = await TestHttp.PostAsync(client, ReplayPath(deadLetter.Id), tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
    }

    [Fact]
    public async Task Replay_ConcurrentCalls_OnlyOneSucceeds()
    {
        var tenant = TestHttp.NewTenant();
        var (_, deadLetter) = await DeadLetterSeed.DeadLetteredOutboxMessageAsync(fixture, tenant);
        using var client = fixture.CreateClient();

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 5)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                return await TestHttp.PostAsync(client, ReplayPath(deadLetter.Id), tenant, TestHttp.NewKey());
            }))
            .ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(requests);

        try
        {
            var statuses = responses.Select(r => r.StatusCode).ToArray();
            Assert.Single(statuses, s => s == HttpStatusCode.OK);
            Assert.All(statuses.Where(s => s != HttpStatusCode.OK),
                s => Assert.Contains(s, new[] { HttpStatusCode.Conflict, HttpStatusCode.NotFound }));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    private static string ReplayPath(Guid id) => $"/api/dlq/{id}/replay";
}
