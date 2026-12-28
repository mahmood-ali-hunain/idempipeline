using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.Inbox;
using IdemPipeline.Infrastructure.Outbox;
using IdemPipeline.Infrastructure.Persistence;
using IdemPipeline.Infrastructure.Pruning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdemPipeline.Infrastructure;

public static class DependencyInjection
{
    public const string PostgresConnectionName = "Postgres";

    /// <summary>
    /// Registers <see cref="IdemPipelineDbContext"/> (scoped). The connection string is read when the
    /// context is first created, so test hosts can override configuration after Program runs.
    /// No retrying execution strategy: it is incompatible with the user-initiated transactions
    /// the idempotency middleware relies on.
    /// </summary>
    public static IServiceCollection AddIdemPipelinePersistence(this IServiceCollection services)
    {
        services.AddDbContext<IdemPipelineDbContext>((sp, options) =>
        {
            var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString(PostgresConnectionName)
                ?? throw new InvalidOperationException($"Connection string '{PostgresConnectionName}' is not configured.");
            options.UseNpgsql(connectionString);
        });

        return services;
    }

    /// <summary>
    /// Registers the outbox publishing pipeline and its dispatcher. The caller binds and validates
    /// <see cref="OutboxDispatcherOptions"/> (the Api composition root does, with ValidateOnStart).
    /// </summary>
    public static IServiceCollection AddIdemPipelineOutbox(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // The publisher delivers to in-process consumers through the inbox + ordering checks.
        // LoggingEventPublisher stays as the "transport" log line it writes first.
        services.AddScoped<LoggingEventPublisher>();
        services.AddScoped<IEventPublisher, InboxAwareEventPublisher>();
        services.AddScoped<IInboxConsumer, SampleAuditConsumer>();
        // Real persistence consumer; runs next to the audit consumer (both receive every message).
        services.AddScoped<IInboxConsumer, NotificationConsumer>();
        services.AddHostedService<OutboxDispatcherBackgroundService>();
        // Read-only watchdog for rows stuck in Processing; binds OutboxReconciliationOptions (caller validates).
        services.AddHostedService<OutboxReconciliationBackgroundService>();
        // Retention cleanup; binds IdempotencyPruningOptions (caller validates). Registered as a singleton
        // first so tests and tools can resolve it and call PruneOnceAsync.
        services.AddSingleton<IdempotencyPruningBackgroundService>();
        services.AddHostedService(sp => sp.GetRequiredService<IdempotencyPruningBackgroundService>());
        return services;
    }
}
