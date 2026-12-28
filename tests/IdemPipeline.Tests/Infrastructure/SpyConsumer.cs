using System.Collections.Concurrent;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.Inbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace IdemPipeline.Tests.Infrastructure;

/// <summary>Counts how often each message's effect actually ran. Registered as a singleton.</summary>
public sealed class SpyConsumer : IInboxConsumer
{
    public const string Name = "spy";

    private readonly ConcurrentDictionary<Guid, int> _handled = new();

    public string ConsumerName => Name;

    public int HandledCount(Guid messageId) => _handled.GetValueOrDefault(messageId);

    public Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        _handled.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }
}

/// <summary>The normal host plus <see cref="SpyConsumer"/> next to the audit consumer.</summary>
public sealed class SpyConsumerApiFixture : IdemPipelineApiFixture
{
    public SpyConsumer Spy { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services => services.AddSingleton<IInboxConsumer>(Spy));
}
