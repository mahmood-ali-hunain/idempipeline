using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Api.Security;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Tests.Security;

/// <summary>Uses the Testing host with the dev header fallback, so the "dev" principal stands in for an admin.</summary>
public sealed class AuditLogTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task SuccessfulReplay_WritesAnAuditRow()
    {
        var tenant = TestHttp.NewTenant();
        var (_, deadLetter) = await DeadLetterSeed.DeadLetteredOutboxMessageAsync(fixture, tenant);
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(client, $"/api/dlq/{deadLetter.Id}/replay", tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var rows = await fixture.QueryAsync(db => db.AuditLogs.AsNoTracking()
            .Where(a => a.TargetId == deadLetter.Id.ToString()).ToListAsync());
        var row = Assert.Single(rows);
        Assert.Equal(AuditEndpoints.DlqReplayAction, row.Action);
        Assert.Equal("DeadLetter", row.TargetType);
        Assert.Equal(tenant, row.TenantId);
        Assert.Equal(SecurityRoles.Dev, row.ActorRole);
        Assert.Equal(ApiKeyAuthenticationHandler.FallbackKeyId, row.ActorKeyId);
    }

    [Fact]
    public async Task FailedReplay_WritesNoAuditRow()
    {
        var tenant = TestHttp.NewTenant();
        var missing = Guid.NewGuid();
        using var client = fixture.CreateClient();

        using var response = await TestHttp.PostAsync(client, $"/api/dlq/{missing}/replay", tenant, TestHttp.NewKey());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var count = await fixture.QueryAsync(db => db.AuditLogs.CountAsync(a => a.TargetId == missing.ToString()));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task Resolve_WritesAnAuditRow()
    {
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();
        using var client = fixture.CreateClient();

        using var uncertain = await TestHttp.PostAsync(client, "/api/charges?simulate-uncertain=true", tenant, key, new { amount = 5m, currency = "USD" });
        Assert.Equal(HttpStatusCode.InternalServerError, uncertain.StatusCode);

        using var resolved = await TestHttp.PostAsync(
            client, $"/api/idempotency/{key}/resolve", tenant, $"resolve-{key}", new { resolution = "not-applied" });
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);

        var rows = await fixture.QueryAsync(db => db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditEndpoints.IdempotencyResolveAction && a.TenantId == tenant).ToListAsync());
        var row = Assert.Single(rows);
        Assert.Equal($"{key}:not-applied", row.TargetId);
    }

    [Fact]
    public async Task GetAudit_ListsNewestFirst_AndHonoursLimit()
    {
        var tenant = TestHttp.NewTenant();
        using var client = fixture.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            var (_, deadLetter) = await DeadLetterSeed.DeadLetteredOutboxMessageAsync(fixture, tenant);
            using var replay = await TestHttp.PostAsync(client, $"/api/dlq/{deadLetter.Id}/replay", tenant, TestHttp.NewKey());
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        }

        using var response = await TestHttp.GetAsync(client, "/api/audit?limit=2", tenant);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AuditListResponse>();

        Assert.NotNull(body);
        Assert.Equal(2, body.Items.Count);
        Assert.True(body.Items[0].CreatedAt >= body.Items[1].CreatedAt);

        using var tooMany = await TestHttp.GetAsync(client, "/api/audit?limit=501", tenant);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
    }
}
