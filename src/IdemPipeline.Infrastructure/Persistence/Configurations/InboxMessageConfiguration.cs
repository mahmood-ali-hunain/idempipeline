using IdemPipeline.Domain.Inbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessage>
{
    public void Configure(EntityTypeBuilder<InboxMessage> builder)
    {
        builder.ToTable("InboxMessages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();

        builder.Property(m => m.ConsumerName).HasMaxLength(InboxMessage.MaxConsumerNameLength).IsRequired();
        builder.Property(m => m.MessageId).IsRequired();
        builder.Property(m => m.ProcessedAt).IsRequired();

        // Consumer dedupe (invariant #4). InboxAwareEventPublisher inserts with ON CONFLICT DO NOTHING on it.
        builder.HasIndex(m => new { m.ConsumerName, m.MessageId }).IsUnique();
    }
}
