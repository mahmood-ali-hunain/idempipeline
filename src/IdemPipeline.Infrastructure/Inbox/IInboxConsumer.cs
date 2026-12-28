using IdemPipeline.Domain.Outbox;

namespace IdemPipeline.Infrastructure.Inbox;

/// <summary>
/// An in-process consumer of outbox messages. <see cref="HandleAsync"/> runs inside the inbox
/// transaction on the scoped IdemPipelineDbContext: write effects through that context (they are
/// saved and committed together with the inbox row), and make no external calls.
/// </summary>
public interface IInboxConsumer
{
    /// <summary>Stable name; part of the inbox dedupe key. Renaming it makes every message look new.</summary>
    string ConsumerName { get; }

    Task HandleAsync(OutboxMessage message, CancellationToken ct);
}
