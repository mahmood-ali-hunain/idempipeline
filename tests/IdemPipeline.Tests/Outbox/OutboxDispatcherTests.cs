using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.Outbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdemPipeline.Tests.Outbox;

public sealed class OutboxDispatcherTests(IdemPipelineApiFixture fixture, FailingPublisherApiFixture failingFixture)
    : IClassFixture<IdemPipelineApiFixture>, IClassFixture<FailingPublisherApiFixture>
{
    [Fact]
    public async Task Dispatcher_PublishesPendingOutboxMessage()
    {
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
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.DeadLetteredAt);
    }

    [Fact]
    public async Task Dispatcher_RetriesOnPublisherFailure_ThenDeadLetters()
    {
        var message = TestMessages.ChargeCreated();
        await failingFixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        });

        var stored = await failingFixture.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == message.Id),
            m => m.Status == OutboxStatus.DeadLettered,
            TimeSpan.FromSeconds(15));

        Assert.Equal(OutboxStatus.DeadLettered, stored.Status);
        Assert.Equal(FailingPublisherApiFixture.MaxAttempts, stored.Attempts);
        Assert.NotNull(stored.DeadLetteredAt);
        Assert.True(ThrowingEventPublisher.Calls(message.Id) >= FailingPublisherApiFixture.MaxAttempts);
    }
}

/// <summary>A host whose publisher always throws, with a short retry budget.</summary>
public sealed class FailingPublisherApiFixture : IdemPipelineApiFixture
{
    public const int MaxAttempts = 2;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting($"{OutboxDispatcherOptions.SectionName}:{nameof(OutboxDispatcherOptions.MaxAttempts)}", "2");
        builder.UseSetting($"{OutboxDispatcherOptions.SectionName}:{nameof(OutboxDispatcherOptions.BackoffBaseSeconds)}", "1");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEventPublisher>();
            services.AddScoped<IEventPublisher, ThrowingEventPublisher>();
        });
    }
}

public sealed class ThrowingEventPublisher : IEventPublisher
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> CallCounts = new();

    public static int Calls(Guid messageId) => CallCounts.GetValueOrDefault(messageId);

    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        CallCounts.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        throw new InvalidOperationException("Simulated transport failure.");
    }
}
