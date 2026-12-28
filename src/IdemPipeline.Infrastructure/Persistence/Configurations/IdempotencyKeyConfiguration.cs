using IdemPipeline.Domain.Idempotency;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class IdempotencyKeyConfiguration : IEntityTypeConfiguration<IdempotencyKey>
{
    public void Configure(EntityTypeBuilder<IdempotencyKey> builder)
    {
        builder.ToTable("IdempotencyKeys");
        builder.HasKey(k => k.Id);
        builder.Property(k => k.Id).ValueGeneratedNever();

        builder.Property(k => k.TenantId).HasMaxLength(IdempotencyKey.MaxTenantIdLength).IsRequired();
        builder.Property(k => k.Key).HasMaxLength(IdempotencyKey.MaxKeyLength).IsRequired();
        builder.Property(k => k.RequestHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(k => k.ResponseJson).HasColumnType("jsonb");
        builder.Property(k => k.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(k => k.CreatedAt).IsRequired();

        // The concurrency primitive: PostgreSQL decides which duplicate wins. Never replace with check-then-act (two requests can both see "not exists").
        builder.HasIndex(k => new { k.TenantId, k.Key }).IsUnique();
    }
}
