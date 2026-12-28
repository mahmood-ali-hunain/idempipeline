using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Infrastructure.Pruning;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static IdemPipeline.Tests.Infrastructure.TestHttp;

namespace IdemPipeline.Tests.Pruning;

public sealed class PruningTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task OldCompletedKey_IsDeleted_RecentKeyIsKept()
    {
        var tenant = NewTenant();
        var oldKey = NewKey();
        var recentKey = NewKey();
        var now = DateTimeOffset.UtcNow;
        var hash = new string('a', 64);

        await fixture.ExecuteAsync(async db =>
        {
            // Default retention is 30 days: one key far past it, one well inside it.
            var old = new IdempotencyKey(tenant, oldKey, hash, now.AddDays(-91));
            old.Complete("""{"ok":true}""", now.AddDays(-90));
            var recent = new IdempotencyKey(tenant, recentKey, hash, now.AddDays(-2));
            recent.Complete("""{"ok":true}""", now.AddDays(-1));
            db.IdempotencyKeys.AddRange(old, recent);
            await db.SaveChangesAsync();
        });

        // The hosted service only prunes once per RunIntervalHours; run one pass directly.
        var pruner = fixture.Factory.Services.GetRequiredService<IdempotencyPruningBackgroundService>();
        var result = await pruner.PruneOnceAsync(CancellationToken.None);

        Assert.True(result.CompletedKeys >= 1, $"Expected at least 1 completed key pruned, got {result.CompletedKeys}.");

        var remaining = await fixture.QueryAsync(db =>
            db.IdempotencyKeys.Where(k => k.TenantId == tenant).Select(k => k.Key).ToListAsync());
        Assert.Equal([recentKey], remaining);
    }
}
