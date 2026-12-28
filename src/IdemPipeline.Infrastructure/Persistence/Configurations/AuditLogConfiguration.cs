using IdemPipeline.Domain.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IdemPipeline.Infrastructure.Persistence.Configurations;

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("AuditLogs");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();

        builder.Property(a => a.ActorKeyId).HasMaxLength(128);
        builder.Property(a => a.ActorRole).HasMaxLength(32).IsRequired();
        builder.Property(a => a.Action).HasMaxLength(AuditLog.MaxActionLength).IsRequired();
        builder.Property(a => a.TargetType).HasMaxLength(64).IsRequired();
        builder.Property(a => a.TargetId).HasMaxLength(AuditLog.MaxTargetLength);
        builder.Property(a => a.TenantId).HasMaxLength(64);
        builder.Property(a => a.SourceIp).HasMaxLength(64);
        builder.Property(a => a.CreatedAt).IsRequired();

        builder.HasIndex(a => a.CreatedAt);
    }
}
