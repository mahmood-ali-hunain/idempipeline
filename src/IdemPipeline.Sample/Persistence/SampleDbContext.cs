using IdemPipeline.Audit;
using IdemPipeline.Sample.Charges;
using IdemPipeline.DeadLetter;
using IdemPipeline.Idempotency;
using IdemPipeline.Inbox;
using IdemPipeline.Sample.Notifications;
using IdemPipeline.Ordering;
using IdemPipeline.Outbox;
using IdemPipeline.Persistence;
using IdemPipeline.Sample.Refunds;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Sample.Persistence;

public sealed class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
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

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // The library's tables (idempotency keys, outbox, inbox, ordering, DLQ, audit) ...
        modelBuilder.ApplyIdemPipeline();

        // ... plus this application's own entities.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(SampleDbContext).Assembly);
    }
}
