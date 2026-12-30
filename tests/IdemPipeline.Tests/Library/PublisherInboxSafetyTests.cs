using System.Collections.Concurrent;
using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdemPipeline.Tests.Library;

/// <summary>A custom transport (stands in for a broker call). Counts calls per message.</summary>
public sealed class TransportSpy : IEventPublisher
{
    public static readonly ConcurrentDictionary<Guid, int> Calls = new();

    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        Calls.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }
}

/// <summary>Custom transport registered the safe way: <c>AddIdemPipelinePublisher&lt;T&gt;()</c>.</summary>
public sealed class SafePublisherFixture : IdemPipelineApiFixture
{
    public SpyConsumer Spy { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IInboxConsumer>(Spy);
            services.AddIdemPipelinePublisher<TransportSpy>();
        });
}

/// <summary>The footgun, kept as a test: a plain replacement bypasses the inbox. Documents why the helper exists.</summary>
public sealed class PlainReplacementFixture : IdemPipelineApiFixture
{
    public SpyConsumer Spy { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IInboxConsumer>(Spy);
            services.RemoveAll<IEventPublisher>();
            services.AddScoped<IEventPublisher, TransportSpy>();
        });
}

public sealed class PublisherInboxSafetyTests(SafePublisherFixture safe, PlainReplacementFixture plain)
    : IClassFixture<SafePublisherFixture>, IClassFixture<PlainReplacementFixture>
{
    [Fact]
    public async Task AddIdemPipelinePublisher_RunsCustomTransport_AndInboxConsumers()
    {
        var message = TestMessages.ChargeCreated();
        await Seed(safe, message);

        await WaitDispatched(safe, message);

        Assert.Equal(1, TransportSpy.Calls.GetValueOrDefault(message.Id));
        Assert.Equal(1, safe.Spy.HandledCount(message.Id));
        Assert.Equal(1, await safe.QueryAsync(db =>
            db.InboxMessages.CountAsync(m => m.ConsumerName == SpyConsumer.Name && m.MessageId == message.Id)));
    }

    [Fact]
    public async Task AddIdemPipelinePublisher_InboxStillDedupes_OnRedelivery()
    {
        var message = TestMessages.ChargeCreated();
        await using var scope = safe.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        await publisher.PublishAsync(message, CancellationToken.None);
        await publisher.PublishAsync(message, CancellationToken.None);

        Assert.Equal(2, TransportSpy.Calls.GetValueOrDefault(message.Id)); // transport is at-least-once
        Assert.Equal(1, safe.Spy.HandledCount(message.Id));                // the inbox absorbed the duplicate
    }

    [Fact]
    public async Task PlainIEventPublisherReplacement_SkipsInboxConsumers_Documented()
    {
        var message = TestMessages.ChargeCreated();
        await Seed(plain, message);

        await WaitDispatched(plain, message);

        Assert.Equal(1, TransportSpy.Calls.GetValueOrDefault(message.Id));
        Assert.Equal(0, plain.Spy.HandledCount(message.Id));
    }

    private static Task Seed(IdemPipelineApiFixture fixture, OutboxMessage message) =>
        fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        });

    private static async Task WaitDispatched(IdemPipelineApiFixture fixture, OutboxMessage message)
    {
        var stored = await fixture.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == message.Id),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(10));
        Assert.Equal(OutboxStatus.Dispatched, stored.Status);
    }
}
