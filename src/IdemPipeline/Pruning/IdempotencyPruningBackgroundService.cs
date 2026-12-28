using IdemPipeline.DeadLetter;
using IdemPipeline.Inbox;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Pruning;

/// <summary>Rows deleted by one pruning run. -1 means that step failed (the error was logged).</summary>
public sealed record PruningResult(int CompletedKeys, int UncertainKeys, int InboxMessages, int OutboxMessages);

/// <summary>
/// Retention cleanup for idempotency keys, inbox rows and dispatched outbox rows.
///
/// Why each delete is safe:
/// - Idempotency keys: the Charges table has no FK to IdempotencyKeys (checked: the model has no FKs at
///   all), so keys can go first. A retry with a pruned key is still caught by the Charges unique index
///   on (TenantId, IdempotencyKey): it fails instead of creating a second charge.
/// - Inbox rows: if a pruned message were ever delivered again, the per-aggregate sequence check
///   quarantines it as stale instead of applying it twice.
/// - Outbox rows: only Dispatched ones, and never one an un-replayed dead letter still points at
///   (a quarantined event's outbox row is Dispatched, and replay needs it).
/// Each step runs on its own, so one failure doesn't stop the others or the loop.
/// </summary>
public sealed partial class IdempotencyPruningBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<PruningOptions> options,
    TimeProvider clock,
    ILogger<IdempotencyPruningBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromHours(options.Value.RunIntervalHours);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, clock, stoppingToken);
                await PruneOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>One pruning pass. Public so tests (and an operator tool) can run it without waiting an interval.</summary>
    public async Task<PruningResult> PruneOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = clock.GetUtcNow();
        var keyCutoff = now.AddDays(-settings.IdempotencyRetentionDays);
        var inboxCutoff = now.AddDays(-settings.InboxRetentionDays);
        var outboxCutoff = now.AddDays(-settings.OutboxDispatchedRetentionDays);

        var completed = await RunStepAsync("idempotency keys (Completed)", db => db.Set<IdempotencyKey>()
            .Where(k => k.Status == IdempotencyStatus.Completed && k.CompletedAt < keyCutoff)
            .ExecuteDeleteAsync(cancellationToken), cancellationToken);

        // Same retention for Uncertain keys, as configured. Deleting one unblocks retries with that key
        // even though nobody reconciled it, so it gets its own warning.
        var uncertain = await RunStepAsync("idempotency keys (Uncertain)", db => db.Set<IdempotencyKey>()
            .Where(k => k.Status == IdempotencyStatus.Uncertain && k.CompletedAt < keyCutoff)
            .ExecuteDeleteAsync(cancellationToken), cancellationToken);
        if (uncertain > 0)
        {
            LogUncertainPruned(logger, uncertain, settings.IdempotencyRetentionDays);
        }

        var inbox = await RunStepAsync("inbox messages", db => db.Set<InboxMessage>()
            .Where(m => m.ProcessedAt < inboxCutoff)
            .ExecuteDeleteAsync(cancellationToken), cancellationToken);

        var outbox = await RunStepAsync("dispatched outbox messages", db => db.Set<OutboxMessage>()
            .Where(m => m.Status == OutboxStatus.Dispatched
                && m.CreatedAt < outboxCutoff
                && !db.Set<DeadLetterMessage>().Any(d => d.SourceMessageId == m.Id && d.ReplayedAt == null))
            .ExecuteDeleteAsync(cancellationToken), cancellationToken);

        LogCycle(logger, completed, uncertain, inbox, outbox);
        return new PruningResult(completed, uncertain, inbox, outbox);
    }

    private async Task<int> RunStepAsync(
        string step, Func<DbContext, Task<int>> delete, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            return await delete(scope.ServiceProvider.GetRequiredService<DbContext>());
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogStepFailed(logger, step, ex);
            return -1;
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Pruning run done: {CompletedKeys} completed keys, {UncertainKeys} uncertain keys, {InboxMessages} inbox rows, {OutboxMessages} dispatched outbox rows deleted (-1 = step failed).")]
    private static partial void LogCycle(ILogger logger, int completedKeys, int uncertainKeys, int inboxMessages, int outboxMessages);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Pruned {Count} Uncertain idempotency key(s) older than {Days} days that were never reconciled; retries with those keys are no longer blocked.")]
    private static partial void LogUncertainPruned(ILogger logger, int count, int days);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pruning step '{Step}' failed; continuing with the next step.")]
    private static partial void LogStepFailed(ILogger logger, string step, Exception exception);
}
