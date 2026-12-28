using IdemPipeline.Infrastructure.Persistence;
using IdemPipeline.Infrastructure.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Infrastructure.Outbox;

/// <summary>
/// Periodically reports outbox rows stuck in Processing far past their lease (see <see cref="StuckOutboxQuery"/>).
/// Read-only: it never changes a row. A live dispatcher re-claims expired leases by itself, so a stuck row
/// means no dispatcher is running, or one keeps dying on that row. That needs a human, not an automatic fix.
///
/// Lease tokens (<see cref="IdemPipeline.Domain.Outbox.OutboxMessage.LeaseToken"/>): because this service never
/// reclaims or rewrites a row, it has no token to clear or set. Reclaiming is the dispatcher's job, and it
/// always stamps a NEW token, which is what fences off the previous holder. Choosing "reconciliation reclaims
/// the row" would have meant a second writer of the claim state; we kept a single one on purpose.
/// </summary>
public sealed partial class OutboxReconciliationBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxReconciliationOptions> reconciliationOptions,
    IOptions<OutboxDispatcherOptions> dispatcherOptions,
    TimeProvider clock,
    ILogger<OutboxReconciliationBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reconciliation = reconciliationOptions.Value;
        var dispatcher = dispatcherOptions.Value;
        var interval = TimeSpan.FromMinutes(reconciliation.CheckIntervalMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using (var scope = scopeFactory.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<IdemPipelineDbContext>();
                    var stuck = await StuckOutboxQuery
                        .Stuck(db, clock.GetUtcNow(), reconciliation, dispatcher)
                        .CountAsync(stoppingToken);

                    // A level, not an increment: every check replaces the gauge with the current count (0 included).
                    IdemPipelineMetrics.SetOutboxStuck(stuck);
                    if (stuck > 0)
                    {
                        LogStuck(logger, stuck, reconciliation.StuckMultiplier, dispatcher.ProcessingLeaseSeconds);
                    }
                }

                await Task.Delay(interval, clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogCheckFailed(logger, ex);
                try
                {
                    await Task.Delay(ErrorDelay, clock, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Count} outbox message(s) stuck in Processing for more than {Multiplier} x the {LeaseSeconds}s lease. Is a dispatcher running?")]
    private static partial void LogStuck(ILogger logger, int count, int multiplier, int leaseSeconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox reconciliation check failed; retrying in 1 minute.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);
}
