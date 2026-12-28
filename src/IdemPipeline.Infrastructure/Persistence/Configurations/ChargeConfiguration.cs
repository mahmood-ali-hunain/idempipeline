using IdemPipeline.Domain.Charges;
using IdemPipeline.Domain.Idempotency;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class ChargeConfiguration : IEntityTypeConfiguration<Charge>
{
    public void Configure(EntityTypeBuilder<Charge> builder)
    {
        builder.ToTable("Charges");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();

        builder.Property(c => c.TenantId).HasMaxLength(IdempotencyKey.MaxTenantIdLength).IsRequired();
        builder.Property(c => c.IdempotencyKey).HasMaxLength(IdempotencyKey.MaxKeyLength).IsRequired();
        builder.Property(c => c.Amount).HasPrecision(19, 4).IsRequired();
        builder.Property(c => c.Currency).HasMaxLength(Charge.CurrencyLength).IsFixedLength().IsRequired();
        builder.Property(c => c.CreatedAt).IsRequired();

        // Defence in depth: even if the idempotency layer were bypassed, one key can't produce two charges.
        builder.HasIndex(c => new { c.TenantId, c.IdempotencyKey }).IsUnique();
    }
}
