namespace IdemPipeline.Domain.Outbox;

/// <summary>
/// Sends an outbox message to the outside world. Delivery is at-least-once: the dispatcher
/// may call this more than once for the same message (for example, after a crash between
/// publishing and marking the row as published), so consumers dedupe on
/// <see cref="OutboxMessage.Id"/>.
/// </summary>
public interface IEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}
