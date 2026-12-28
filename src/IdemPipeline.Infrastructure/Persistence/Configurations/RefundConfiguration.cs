using IdemPipeline.Domain.Charges;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Domain.Refunds;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("Refunds");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();

        builder.Property(r => r.TenantId).HasMaxLength(IdempotencyKey.MaxTenantIdLength).IsRequired();
        builder.Property(r => r.IdempotencyKey).HasMaxLength(IdempotencyKey.MaxKeyLength).IsRequired();
        builder.Property(r => r.ChargeId).IsRequired();
        builder.Property(r => r.Amount).HasPrecision(19, 4).IsRequired();
        builder.Property(r => r.Currency).HasMaxLength(Charge.CurrencyLength).IsFixedLength().IsRequired();
        builder.Property(r => r.CreatedAt).IsRequired();

        // Defence in depth, same as Charges: even if the idempotency layer were bypassed, one key can't produce two refunds.
        builder.HasIndex(r => new { r.TenantId, r.IdempotencyKey }).IsUnique();
    }
}
