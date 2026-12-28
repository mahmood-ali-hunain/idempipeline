using IdemPipeline.Audit;
using IdemPipeline.DeadLetter;
using IdemPipeline.Idempotency;
using IdemPipeline.Inbox;
using IdemPipeline.Ordering;
using IdemPipeline.Outbox;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Persistence;

/// <summary>EF Core model registration.</summary>
public static class ModelBuilderExtensions
{
    /// <summary>
    /// Registers the IdemPipeline tables: IdempotencyKeys, OutboxMessages, InboxMessages, AggregateSequences,
    /// DeadLetterMessages and AuditLogs (with their unique indexes). Call it from <c>OnModelCreating</c>, then
    /// create your own migration; the library ships no authoritative migrations.
    /// </summary>
    public static ModelBuilder ApplyIdemPipeline(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfiguration(new Configurations.IdempotencyKeyConfiguration());
        modelBuilder.ApplyConfiguration(new Configurations.OutboxMessageConfiguration());
        modelBuilder.ApplyConfiguration(new Configurations.InboxMessageConfiguration());
        modelBuilder.ApplyConfiguration(new Configurations.AggregateSequenceConfiguration());
        modelBuilder.ApplyConfiguration(new Configurations.DeadLetterMessageConfiguration());
        modelBuilder.ApplyConfiguration(new Configurations.AuditLogConfiguration());
        return modelBuilder;
    }
}
