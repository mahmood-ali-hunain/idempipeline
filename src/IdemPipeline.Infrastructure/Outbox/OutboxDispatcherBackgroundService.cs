using System.Diagnostics;
using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.DeadLetter;
using IdemPipeline.Infrastructure.Persistence;
using IdemPipeline.Infrastructure.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Infrastructure.Outbox;

/// <summary>
/// Publishes committed outbox rows at-least-once.
///
/// Each loop: (1) claim a batch in a short transaction with FOR UPDATE SKIP LOCKED, so several
/// dispatcher instances share work without blocking or double-claiming, and mark it Processing
/// with a lease; (2) publish each row and record the outcome; (3) poll again, immediately if the
/// batch was non-empty. A crash between publishing and recording "Dispatched" means the row is
/// published again later. That is deliberate: consumers dedupe on the message id (inbox).
/// </summary>
public sealed partial class OutboxDispatcherBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxDispatcherOptions> options,
    TimeProvider clock,
    ILogger<OutboxDispatcherBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(5);

    private readonly OutboxDispatcherOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var batch = await ClaimBatchAsync(stoppingToken);
                foreach (var message in batch)
                {
                    await PublishOneAsync(message, stoppingToken);
                }

                if (batch.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_options.PollIntervalSeconds), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown. Claimed-but-unpublished rows are reclaimed after their lease expires.
                break;
            }
            catch (Exception ex)
            {
                LogBatchFailed(logger, ex);
                try
                {
                    await Task.Delay(ErrorDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Claims due rows: Pending ones, and Processing ones whose lease ran out (a dead dispatcher's).</summary>
    private async Task<List<OutboxMessage>> ClaimBatchAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdemPipelineDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Status is stored as text (OutboxMessageConfiguration: HasConversion<string>()).
        // The batch size is sent as a bind parameter.
        var batch = await db.OutboxMessages
            .FromSql($"""
                SELECT * FROM "OutboxMessages"
                WHERE "Status" IN ('Pending', 'Processing') AND "NextAttemptAt" <= now()
                ORDER BY "CreatedAt"
                LIMIT {_options.BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);

        if (batch.Count == 0)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return batch;
        }

        var leaseUntil = clock.GetUtcNow().AddSeconds(_options.ProcessingLeaseSeconds);
        foreach (var message in batch)
        {
            message.MarkProcessing(leaseUntil);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return batch;
    }

    private async Task PublishOneAsync(OutboxMessage message, CancellationToken ct)
    {
        // A span per message, so the publish, consumer and status-update logs share one TraceId.
        using var activity = IdemPipelineMetrics.ActivitySource.StartActivity("outbox.dispatch", ActivityKind.Producer);
        activity?.SetTag("messaging.message.id", message.Id);
        activity?.SetTag("idempipeline.event_type", message.EventType);

        // A scope per message: a consumer failure for one message can't leave state behind for the next.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdemPipelineDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        Exception? failure = null;
        try
        {
            await publisher.PublishAsync(message, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            failure = ex;
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
        }

        // The publisher may have used (and cleared) the same scoped DbContext; start clean and
        // track the claimed row so only the columns changed below are written.
        db.ChangeTracker.Clear();
        db.OutboxMessages.Attach(message);

        var now = clock.GetUtcNow();
        if (failure is null)
        {
            message.MarkDispatched();
            await db.SaveChangesAsync(ct);
            IdemPipelineMetrics.OutboxDispatched.Add(1);
            IdemPipelineMetrics.OutboxLagSeconds.Record(Math.Max(0, (now - message.CreatedAt).TotalSeconds));
            return;
        }

        var deadLettered = message.RecordFailure(now, _options.MaxAttempts, _options.Backoff);
        if (!deadLettered)
        {
            await db.SaveChangesAsync(ct);
        }
        else
        {
            // The status change and the DLQ row commit together: a dead-lettered message is always visible in the DLQ.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            await DeadLetterWriter.UpsertAsync(db, new DeadLetterMessage(
                DeadLetterMessage.OutboxSource,
                message.Id,
                DeadLetterWriter.TryGetTenantId(message.Payload),
                message.AggregateType,
                message.AggregateId,
                message.SequenceNumber,
                consumerName: null,
                DeadLetterMessage.MaxAttemptsExceeded,
                failure.Message,
                message.Payload,
                now), ct);
            await transaction.CommitAsync(ct);
        }

        if (deadLettered)
        {
            IdemPipelineMetrics.OutboxDeadLettered.Add(1);
            LogDeadLettered(logger, failure, message.Id, message.Attempts);
        }
        else
        {
            LogPublishFailed(logger, failure, message.Id, message.Attempts, message.NextAttemptAt);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox dispatcher batch failed; retrying after a short delay.")]
    private static partial void LogBatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Publishing outbox message {MessageId} failed (attempt {Attempts}); next attempt at {NextAttemptAt}.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, Guid messageId, int attempts, DateTimeOffset? nextAttemptAt);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Outbox message {MessageId} dead-lettered after {Attempts} failed attempts.")]
    private static partial void LogDeadLettered(ILogger logger, Exception exception, Guid messageId, int attempts);
}
