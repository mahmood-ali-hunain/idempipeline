using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdemPipeline.Tests.Inbox;

/// <summary>
/// Calls the publisher directly with messages that are NOT in the outbox table, so the background
/// dispatcher never sees them and can't interfere.
/// </summary>
public sealed class InboxOrderingTests(SpyConsumerApiFixture fixture) : IClassFixture<SpyConsumerApiFixture>
{
    [Fact]
    public async Task Consumer_ProcessesSameMessageOnce()
    {
        var message = TestMessages.ChargeCreated();

        await PublishAsync(message);
        await PublishAsync(message);

        var inboxRows = await fixture.QueryAsync(db =>
            db.InboxMessages.CountAsync(m => m.ConsumerName == SpyConsumer.Name && m.MessageId == message.Id));
        Assert.Equal(1, inboxRows);
        Assert.Equal(1, fixture.Spy.HandledCount(message.Id));
    }

    [Fact]
    public async Task OutOfOrderMessage_IsQuarantined_NotApplied()
    {
        var aggregateId = Guid.NewGuid().ToString();
        var first = TestMessages.ChargeCreated(aggregateId, sequenceNumber: 1);
        var third = TestMessages.ChargeCreated(aggregateId, sequenceNumber: 3);

        await PublishAsync(first);
        await PublishAsync(third);

        var lastProcessed = await fixture.QueryAsync(db => db.AggregateSequences
            .Where(s => s.ConsumerName == SpyConsumer.Name && s.AggregateType == first.AggregateType && s.AggregateId == aggregateId)
            .Select(s => s.LastProcessedSequence)
            .SingleAsync());
        Assert.Equal(1, lastProcessed);

        var deadLetters = await fixture.QueryAsync(db => db.DeadLetterMessages
            .Where(d => d.AggregateId == aggregateId)
            .ToListAsync());
        var deadLetter = Assert.Single(deadLetters);
        Assert.Equal(DeadLetterMessage.InboxSource, deadLetter.SourceType);
        Assert.Equal(DeadLetterMessage.OutOfOrder, deadLetter.ErrorCode);
        Assert.Equal(third.Id, deadLetter.SourceMessageId);
        Assert.Equal(3, deadLetter.SequenceNumber);

        // Quarantined means not applied, and no inbox row, so a later replay can still apply it.
        Assert.Equal(1, fixture.Spy.HandledCount(first.Id));
        Assert.Equal(0, fixture.Spy.HandledCount(third.Id));
        Assert.Equal(0, await fixture.QueryAsync(db => db.InboxMessages.CountAsync(m => m.MessageId == third.Id)));
    }

    private async Task PublishAsync(OutboxMessage message)
    {
        await using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IEventPublisher>().PublishAsync(message, CancellationToken.None);
    }
}
