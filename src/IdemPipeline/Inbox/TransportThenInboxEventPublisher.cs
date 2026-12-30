using IdemPipeline.Outbox;

namespace IdemPipeline.Inbox;

/// <summary>
/// Composes your transport publisher with inbox delivery: runs <typeparamref name="TTransport"/> first (broker,
/// HTTP call, ...), then <see cref="InboxAwareEventPublisher"/> (inbox dedupe, per-aggregate ordering, every
/// registered <see cref="IInboxConsumer"/>). Registered by <c>AddIdemPipelinePublisher&lt;TTransport&gt;()</c>, so a
/// custom publisher can no longer bypass the inbox by accident.
/// If the transport throws, the inbox step is not reached and the dispatcher retries the message.
/// </summary>
public sealed class TransportThenInboxEventPublisher<TTransport>(TTransport transport, InboxAwareEventPublisher inbox) : IEventPublisher
    where TTransport : class, IEventPublisher
{
    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        await transport.PublishAsync(message, ct);
        await inbox.PublishAsync(message, ct);
    }
}
