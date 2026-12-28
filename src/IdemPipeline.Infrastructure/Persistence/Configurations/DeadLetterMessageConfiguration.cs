using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Domain.Inbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class DeadLetterMessageConfiguration : IEntityTypeConfiguration<DeadLetterMessage>
{
    public void Configure(EntityTypeBuilder<DeadLetterMessage> builder)
    {
        builder.ToTable("DeadLetterMessages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();

        builder.Property(m => m.SourceType).HasMaxLength(16).IsRequired();
        builder.Property(m => m.SourceMessageId).IsRequired();
        builder.Property(m => m.TenantId).HasMaxLength(IdempotencyKey.MaxTenantIdLength);
        builder.Property(m => m.AggregateType).HasMaxLength(128).IsRequired();
        builder.Property(m => m.AggregateId).HasMaxLength(128).IsRequired();
        builder.Property(m => m.ConsumerName).HasMaxLength(InboxMessage.MaxConsumerNameLength);
        builder.Property(m => m.ErrorCode).HasMaxLength(64).IsRequired();
        builder.Property(m => m.ErrorMessage).HasMaxLength(DeadLetterMessage.MaxErrorMessageLength).IsRequired();
        builder.Property(m => m.Payload).HasColumnType("jsonb").IsRequired();
        builder.Property(m => m.DeadLetteredAt).IsRequired();

        // A message is parked once per source. DeadLetterWriter upserts on this index.
        builder.HasIndex(m => new { m.SourceType, m.SourceMessageId }).IsUnique();
    }
}
