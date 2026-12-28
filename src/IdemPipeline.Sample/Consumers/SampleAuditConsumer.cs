using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using Microsoft.Extensions.Logging;

namespace IdemPipeline.Sample.Consumers;

/// <summary>Sample consumer: records that it saw a charge event. Logs ids only, never the payload.</summary>
public sealed partial class SampleAuditConsumer(ILogger<SampleAuditConsumer> logger) : IInboxConsumer
{
    public const string Name = "audit";

    public string ConsumerName => Name;

    public Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        LogAudit(logger, message.AggregateId, message.SequenceNumber);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "audit: charge {AggregateId} seq {SequenceNumber}")]
    private static partial void LogAudit(ILogger logger, string aggregateId, long sequenceNumber);
}
