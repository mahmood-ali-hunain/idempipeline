using IdemPipeline.Outbox;
using IdemPipeline.Telemetry;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Tests.Outbox;

/// <summary>The dispatched counter must move (in-process and on /metrics) when the dispatcher publishes a row.</summary>
public sealed class OutboxMetricsTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task DispatchingOneMessage_IncrementsOutboxDispatched_OnPrometheusMirrorAndMetricsEndpoint()
    {
        var before = IdemPipelineMetrics.PrometheusMirrors.OutboxDispatched.Value;
        var message = TestMessages.ChargeCreated();
        await fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        });

        var stored = await fixture.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == message.Id),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(10));
        Assert.Equal(OutboxStatus.Dispatched, stored.Status);

        // Other tests in the process may dispatch too, so assert on growth, not an exact value.
        Assert.True(IdemPipelineMetrics.PrometheusMirrors.OutboxDispatched.Value >= before + 1);

        var text = await fixture.CreateClient().GetStringAsync("/metrics");
        var line = text.Split('\n').Single(l => l.StartsWith("idempipeline_outbox_dispatched_total ", StringComparison.Ordinal));
        var value = double.Parse(line.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(value >= 1, line);
    }
}
