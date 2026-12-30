using IdemPipeline.Health;
using IdemPipeline.Idempotency;
using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using IdemPipeline.Pruning;
using IdemPipeline.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace IdemPipeline;

/// <summary>Library-wide constants.</summary>
public static class IdemPipelineDefaults
{
    /// <summary>Name of the connection string the sample (and the production startup guard) look for.</summary>
    public const string PostgresConnectionName = "Postgres";
}

/// <summary>
/// DI entry points. Every method validates its options with data annotations and fails the host at startup
/// (<c>ValidateOnStart</c>) instead of on the first request.
/// </summary>
public static class IdemPipelineServiceCollectionExtensions
{
    /// <summary>
    /// Core registration: the idempotency options, the tenant provider, the clock, and the bridge that lets
    /// library services resolve your DbContext as <see cref="DbContext"/>.
    /// Your <typeparamref name="TDbContext"/> must call <c>modelBuilder.ApplyIdemPipeline()</c> and must NOT use a
    /// retrying execution strategy (it cannot wrap the user-initiated transactions the middleware relies on).
    /// </summary>
    public static IServiceCollection AddIdemPipeline<TDbContext>(
        this IServiceCollection services, Action<IdemPipelineOptions>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<DbContext>(sp => sp.GetRequiredService<TDbContext>());
        services.TryAddScoped<IOutboxWriter, OutboxWriter<TDbContext>>();
        services.TryAddSingleton<ITenantProvider, ClaimsTenantProvider>();
        AddValidated(services, configure);
        return services;
    }

    /// <summary>
    /// Outbox dispatcher (leased claims, fenced status writes, backoff, dead-lettering). The default
    /// <see cref="IEventPublisher"/> only logs. Add your transport with <see cref="AddIdemPipelinePublisher{TPublisher}"/> (keeps the
    /// inbox working), or register a plain <see cref="IEventPublisher"/> if you do not use the inbox.
    /// </summary>
    public static IServiceCollection AddIdemPipelineOutbox(
        this IServiceCollection services, Action<OutboxDispatcherOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<LoggingEventPublisher>();
        services.TryAddScoped<IEventPublisher, LoggingEventPublisher>();
        AddValidated(services, configure);
        services.AddHostedService<OutboxDispatcherBackgroundService>();
        return services;
    }

    /// <summary>
    /// Delivers outbox messages to every registered <see cref="IInboxConsumer"/> through inbox dedupe and
    /// per-aggregate ordering. Makes <see cref="InboxAwareEventPublisher"/> THE <see cref="IEventPublisher"/> (and
    /// registers it as a concrete service too).
    /// <para>
    /// WARNING: registering your own <see cref="IEventPublisher"/> afterwards replaces it, and the inbox and its
    /// consumers then never run. To add a transport, use <see cref="AddIdemPipelinePublisher{TPublisher}"/>.
    /// </para>
    /// </summary>
    public static IServiceCollection AddIdemPipelineInbox(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<LoggingEventPublisher>();
        services.TryAddScoped<InboxAwareEventPublisher>();
        services.Replace(ServiceDescriptor.Scoped<IEventPublisher>(sp => sp.GetRequiredService<InboxAwareEventPublisher>()));
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="TPublisher"/> as your transport (broker, HTTP call, ...) AND keeps inbox
    /// delivery: for every message it runs <typeparamref name="TPublisher"/> first, then
    /// <see cref="InboxAwareEventPublisher"/> (inbox dedupe, ordering, every <see cref="IInboxConsumer"/>).
    /// Use it instead of <c>AddScoped&lt;IEventPublisher, T&gt;()</c> whenever the inbox is in use. Call it after
    /// <see cref="AddIdemPipelineOutbox"/>; order relative to <see cref="AddIdemPipelineInbox"/> does not matter.
    /// </summary>
    public static IServiceCollection AddIdemPipelinePublisher<TPublisher>(this IServiceCollection services)
        where TPublisher : class, IEventPublisher
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<LoggingEventPublisher>();
        services.TryAddScoped<InboxAwareEventPublisher>();
        services.AddScoped<TPublisher>();
        services.Replace(ServiceDescriptor.Scoped<IEventPublisher, TransportThenInboxEventPublisher<TPublisher>>());
        return services;
    }

    /// <summary>
    /// Dead-letter queue support. The DLQ table ships with <c>ApplyIdemPipeline()</c> and rows are written by the
    /// dispatcher and the inbox; this call exists so DLQ setup is explicit and has one place to grow. The
    /// inspect/replay endpoints come from <c>MapIdemPipelineAdminEndpoints</c>.
    /// </summary>
    public static IServiceCollection AddIdemPipelineDlq(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    /// <summary>Retention cleanup of completed keys, inbox rows and dispatched outbox rows.</summary>
    public static IServiceCollection AddIdemPipelinePruning(
        this IServiceCollection services, Action<PruningOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        AddValidated(services, configure);
        // Singleton first so tests and tools can resolve it and call PruneOnceAsync.
        services.TryAddSingleton<IdempotencyPruningBackgroundService>();
        services.AddHostedService(sp => sp.GetRequiredService<IdempotencyPruningBackgroundService>());
        return services;
    }

    /// <summary>Read-only watchdog that reports outbox rows stuck in Processing. Needs <see cref="AddIdemPipelineOutbox"/>.</summary>
    public static IServiceCollection AddIdemPipelineReconciliation(
        this IServiceCollection services, Action<OutboxReconciliationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        AddValidated(services, configure);
        AddValidated<OutboxDispatcherOptions>(services, null);
        services.AddHostedService<OutboxReconciliationBackgroundService>();
        return services;
    }

    /// <summary>Readiness checks tagged "ready": <c>postgres</c> and <c>outbox_lag</c>.</summary>
    public static IHealthChecksBuilder AddIdemPipelineHealthChecks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        return services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"])
            .AddCheck<OutboxLagHealthCheck>("outbox_lag", tags: ["ready"]);
    }

    /// <summary>
    /// Optional wrapper: API-key authentication (X-Api-Key against SHA-256 hashes), the Tenant/Admin
    /// authorization policies, and the <see cref="SecurityOptions"/> they read. Skip it if the app has its own
    /// authentication; then supply an <see cref="ITenantProvider"/> and your own policy names.
    /// </summary>
    public static IServiceCollection AddIdemPipelineSecurity(
        this IServiceCollection services, Action<SecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = services.AddOptions<SecurityOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        // Fail the host at startup on a malformed key entry, or on the header tenant fallback in Production.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SecurityOptions>, SecurityOptionsValidator>());
        options.ValidateOnStart();

        return services.AddIdemPipelineAuth();
    }

    private static void AddValidated<TOptions>(IServiceCollection services, Action<TOptions>? configure)
        where TOptions : class
    {
        var builder = services.AddOptions<TOptions>();
        if (configure is not null)
        {
            builder.Configure(configure);
        }

        builder.ValidateDataAnnotations().ValidateOnStart();
    }
}
