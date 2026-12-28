using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Outbox;

namespace IdemPipeline.Tests.Infrastructure;

public static class DeadLetterSeed
{
    /// <summary>
    /// Seeds an outbox row already in DeadLettered (the dispatcher ignores those) and its DLQ row,
    /// as if the dispatcher had given up on it.
    /// </summary>
    public static async Task<(OutboxMessage Outbox, DeadLetterMessage DeadLetter)> DeadLetteredOutboxMessageAsync(
        IdemPipelineApiFixture fixture, string tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var outbox = TestMessages.ChargeCreated(tenantId: tenantId);
        outbox.RecordFailure(now, maxAttempts: 1, _ => TimeSpan.Zero);

        var deadLetter = OutboxDeadLetterFor(outbox, tenantId, now);

        await fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(outbox);
            db.DeadLetterMessages.Add(deadLetter);
            await db.SaveChangesAsync();
        });

        return (outbox, deadLetter);
    }

    public static DeadLetterMessage OutboxDeadLetterFor(OutboxMessage outbox, string? tenantId, DateTimeOffset at) =>
        new(
            DeadLetterMessage.OutboxSource,
            outbox.Id,
            tenantId,
            outbox.AggregateType,
            outbox.AggregateId,
            outbox.SequenceNumber,
            consumerName: null,
            DeadLetterMessage.MaxAttemptsExceeded,
            "Simulated transport failure.",
            outbox.Payload,
            at);
}
