using IdemPipeline.Sample.Notifications;
using IdemPipeline.Outbox;
using IdemPipeline.Inbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IdemPipeline.Tests.Inbox;

/// <summary>
/// Publishes through <see cref="IEventPublisher"/> with a message that is NOT in the outbox table, so the
/// background dispatcher never sees it and can't interfere (same technique as <see cref="InboxOrderingTests"/>).
/// </summary>
public sealed class NotificationConsumerTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task Publish_CreatesOneNotification_AndRedeliveryDoesNotCreateAnother()
    {
        // AggregateType = "Charge", EventType = "ChargeCreated", sequence 1.
        var message = TestMessages.ChargeCreated();

        await PublishAsync(message);

        var afterFirst = await fixture.QueryAsync(db => db.Notifications
            .Where(n => n.ConsumerName == NotificationConsumer.Name && n.MessageId == message.Id)
            .ToListAsync());
        var notification = Assert.Single(afterFirst);
        Assert.Equal("notification", notification.ConsumerName);
        Assert.Equal(message.AggregateType, notification.AggregateType);
        Assert.Equal(message.AggregateId, notification.AggregateId);

        // Redelivery of the same message: the inbox skips it, so there is still exactly one row.
        await PublishAsync(message);

        var afterSecond = await fixture.QueryAsync(db => db.Notifications
            .CountAsync(n => n.ConsumerName == NotificationConsumer.Name && n.MessageId == message.Id));
        Assert.Equal(1, afterSecond);
    }

    private async Task PublishAsync(OutboxMessage message)
    {
        await using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IEventPublisher>().PublishAsync(message, CancellationToken.None);
    }
}
