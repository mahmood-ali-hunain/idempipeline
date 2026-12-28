using System.Collections.Concurrent;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace IdemPipeline.Tests.Outbox;

/// <summary>
/// Dispatcher fencing: a dispatcher that lost its lease must not overwrite the state written by
/// whoever holds the row now (see OutboxMessage.LeaseToken).
/// </summary>
public sealed class OutboxFencingTests(GatedPublisherApiFixture fixture) : IClassFixture<GatedPublisherApiFixture>
{
    [Fact]
    public async Task Dispatcher_LostLease_DoesNotOverwriteDispatchedState()
    {
        var message = TestMessages.ChargeCreated();
        await fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        });

        // 1. The dispatcher claims the row (Processing + token) and blocks inside publish.
        await GatedPublisher.Started(message.Id).WaitAsync(TimeSpan.FromSeconds(15));
        var claimed = await fixture.QueryAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == message.Id));
        Assert.Equal(OutboxStatus.Processing, claimed.Status);
        Assert.NotNull(claimed.LeaseToken);

        // 2. Another dispatcher "re-claims" the row: same state, a different token.
        var otherToken = Guid.NewGuid();
        Assert.NotEqual(claimed.LeaseToken, otherToken);
        await fixture.ExecuteAsync(db => db.OutboxMessages
            .Where(m => m.Id == message.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.LeaseToken, (Guid?)otherToken)));

        // 3. The first dispatcher's publish now succeeds and it tries to record "Dispatched".
        GatedPublisher.Release(message.Id);
        await fixture.WaitForLogAsync("Lease lost", TimeSpan.FromSeconds(15));

        // 4. Its write was fenced off: the row still shows the other dispatcher's claim.
        var after = await fixture.QueryAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == message.Id));
        Assert.Equal(OutboxStatus.Processing, after.Status);
        Assert.Equal(otherToken, after.LeaseToken);
        Assert.Equal(claimed.NextAttemptAt, after.NextAttemptAt);
        Assert.Equal(0, after.Attempts);
    }
}

/// <summary>A host whose publisher blocks until the test releases it, and which records its warnings.</summary>
public sealed class GatedPublisherApiFixture : IdemPipelineApiFixture
{
    private readonly CapturingLoggerProvider _logs = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEventPublisher>();
            services.AddScoped<IEventPublisher, GatedPublisher>();
            services.AddLogging(logging => logging.AddProvider(_logs));
        });
    }

    public async Task WaitForLogAsync(string fragment, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!_logs.Contains(fragment))
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"No log line containing '{fragment}' within {timeout}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }
}

public sealed class GatedPublisher : IEventPublisher
{
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> StartedSignals = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> Gates = new();

    public static Task Started(Guid id) => StartedSignals.GetOrAdd(id, NewSignal).Task;

    public static void Release(Guid id) => Gates.GetOrAdd(id, NewSignal).TrySetResult();

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        StartedSignals.GetOrAdd(message.Id, NewSignal).TrySetResult();
        await Gates.GetOrAdd(message.Id, NewSignal).Task.WaitAsync(ct);
    }

    private static TaskCompletionSource NewSignal(Guid _) => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _messages = new();

    public bool Contains(string fragment) => _messages.Any(m => m.Contains(fragment, StringComparison.Ordinal));

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(ConcurrentQueue<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => sink.Enqueue(formatter(state, exception));
    }
}
