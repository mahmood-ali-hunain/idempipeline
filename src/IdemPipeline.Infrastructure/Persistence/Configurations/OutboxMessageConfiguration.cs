using IdemPipeline.Domain.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();

        builder.Property(m => m.AggregateType).HasMaxLength(128).IsRequired();
        builder.Property(m => m.AggregateId).HasMaxLength(128).IsRequired();
        builder.Property(m => m.SequenceNumber).IsRequired();
        builder.Property(m => m.EventType).HasMaxLength(128).IsRequired();
        builder.Property(m => m.Payload).HasColumnType("jsonb").IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(m => m.Attempts).IsRequired();
        builder.Property(m => m.CreatedAt).IsRequired();

        // Fencing token (nullable): see OutboxMessage.LeaseToken.
        builder.Property(m => m.LeaseToken);

        // Two events can never claim the same slot in an aggregate's history.
        builder.HasIndex(m => new { m.AggregateType, m.AggregateId, m.SequenceNumber }).IsUnique();

        // Polling index for the dispatcher.
        builder.HasIndex(m => new { m.Status, m.NextAttemptAt });
    }
}
