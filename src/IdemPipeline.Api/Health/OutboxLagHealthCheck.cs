using IdemPipeline.Domain.Outbox;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace IdemPipeline.Api.Health;

/// <summary>
/// Counts outbox rows that are still unpublished (Pending, or Processing under a claim) more than
/// <see cref="StaleAfter"/> after commit. More than <see cref="DegradedThreshold"/> → Degraded;
/// more than <see cref="UnhealthyThreshold"/> → Unhealthy.
/// </summary>
public sealed class OutboxLagHealthCheck(IdemPipelineDbContext db, TimeProvider clock) : IHealthCheck
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    public const int DegradedThreshold = 10;
    public const int UnhealthyThreshold = 100;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var cutoff = clock.GetUtcNow() - StaleAfter;
        var stale = await db.OutboxMessages
            .AsNoTracking()
            .CountAsync(
                m => (m.Status == OutboxStatus.Pending || m.Status == OutboxStatus.Processing) && m.CreatedAt < cutoff,
                cancellationToken);

        var data = new Dictionary<string, object> { ["stale_messages"] = stale };
        var description = $"{stale} outbox message(s) unpublished for more than {StaleAfter.TotalMinutes:0} minutes.";

        return stale switch
        {
            > UnhealthyThreshold => HealthCheckResult.Unhealthy(description, data: data),
            > DegradedThreshold => HealthCheckResult.Degraded(description, data: data),
            _ => HealthCheckResult.Healthy(description, data),
        };
    }
}
