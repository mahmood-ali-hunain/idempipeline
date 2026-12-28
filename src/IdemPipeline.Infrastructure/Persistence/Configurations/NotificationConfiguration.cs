using IdemPipeline.Domain.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Id).ValueGeneratedNever();

        builder.Property(n => n.ConsumerName).HasMaxLength(Notification.MaxConsumerNameLength).IsRequired();
        builder.Property(n => n.MessageId).IsRequired();
        // Same lengths as the OutboxMessages columns they are copied from.
        builder.Property(n => n.AggregateType).HasMaxLength(128).IsRequired();
        builder.Property(n => n.AggregateId).HasMaxLength(128).IsRequired();
        builder.Property(n => n.Payload).HasColumnType("jsonb").IsRequired();
        builder.Property(n => n.CreatedAt).IsRequired();

        // Same pattern as InboxMessages: one notification per (consumer, message). NotificationConsumer
        // inserts with ON CONFLICT DO NOTHING on it.
        builder.HasIndex(n => new { n.ConsumerName, n.MessageId }).IsUnique();
    }
}
