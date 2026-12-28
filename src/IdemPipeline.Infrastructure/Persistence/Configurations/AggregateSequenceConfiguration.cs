using IdemPipeline.Domain.Inbox;
using IdemPipeline.Domain.Ordering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class AggregateSequenceConfiguration : IEntityTypeConfiguration<AggregateSequence>
{
    public void Configure(EntityTypeBuilder<AggregateSequence> builder)
    {
        builder.ToTable("AggregateSequences");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();

        builder.Property(s => s.ConsumerName).HasMaxLength(InboxMessage.MaxConsumerNameLength).IsRequired();
        builder.Property(s => s.AggregateType).HasMaxLength(128).IsRequired();
        builder.Property(s => s.AggregateId).HasMaxLength(128).IsRequired();
        builder.Property(s => s.LastProcessedSequence).IsRequired();
        builder.Property(s => s.UpdatedAt).IsRequired();

        // One position per consumer per aggregate. Upserted with ON CONFLICT DO NOTHING, then locked FOR UPDATE.
        builder.HasIndex(s => new { s.ConsumerName, s.AggregateType, s.AggregateId }).IsUnique();
    }
}
