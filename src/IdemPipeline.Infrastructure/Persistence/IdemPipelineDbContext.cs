using IdemPipeline.Domain.Audit;
using IdemPipeline.Domain.Charges;
using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Domain.Inbox;
using IdemPipeline.Domain.Notifications;
using IdemPipeline.Domain.Ordering;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Domain.Refunds;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Infrastructure.Persistence;

public sealed class IdemPipelineDbContext(DbContextOptions<IdemPipelineDbContext> options) : DbContext(options)
{
    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();

    public DbSet<Charge> Charges => Set<Charge>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    public DbSet<AggregateSequence> AggregateSequences => Set<AggregateSequence>();

    public DbSet<DeadLetterMessage> DeadLetterMessages => Set<DeadLetterMessage>();

    public DbSet<Notification> Notifications => Set<Notification>();

    public DbSet<Refund> Refunds => Set<Refund>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(IdemPipelineDbContext).Assembly);
}
