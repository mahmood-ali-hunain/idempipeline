using IdemPipeline.Domain.Outbox;
using Microsoft.Extensions.Logging;

namespace IdemPipeline.Infrastructure.Outbox;

/// <summary>
/// Stand-in transport: "publishing" means writing one log line. Identifies the message without
/// its payload (payloads are never logged at Information).
/// </summary>
public sealed partial class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        LogPublishing(logger, message.Id, message.EventType, message.AggregateType, message.AggregateId, message.SequenceNumber);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Publishing outbox message {MessageId} type={EventType} aggregate={AggregateType}/{AggregateId} seq={SequenceNumber}")]
    private static partial void LogPublishing(
        ILogger logger, Guid messageId, string eventType, string aggregateType, string aggregateId, long sequenceNumber);
}
