using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Sample.Charges;
using IdemPipeline.Security;
using IdemPipeline.Tests.Infrastructure;
using IdemPipeline.Tests.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdemPipeline.Tests.Library;

/// <summary>
/// The library through the sample host: UseIdempotency&lt;TDbContext&gt;() and IOutboxWriter, exactly as a
/// consumer wires them.
/// </summary>
public sealed class LibraryMiddlewareAndOutboxWriterTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    private static readonly object Body = new { amount = 25m, currency = "EUR" };

    [Fact]
    public async Task UseIdempotency_DuplicateRequest_ReturnsStoredResponse_WithReplayHeader()
    {
        var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();

        var first = await TestHttp.PostAsync(client, "/api/charges", tenant, key, Body);
        var second = await TestHttp.PostAsync(client, "/api/charges", tenant, key, Body);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", Assert.Single(second.Headers.GetValues(IdempotencyHeaders.Replayed)));
        var original = await first.Content.ReadFromJsonAsync<ChargeResponse>();
        var replayed = await second.Content.ReadFromJsonAsync<ChargeResponse>();
        Assert.Equal(original!.ChargeId, replayed!.ChargeId);
    }

    [Fact]
    public async Task UseIdempotency_SameKeyDifferentPayload_Returns422()
    {
        var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();

        await TestHttp.PostAsync(client, "/api/charges", tenant, key, Body);
        var reused = await TestHttp.PostAsync(client, "/api/charges", tenant, key, new { amount = 26m, currency = "EUR" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
    }

    [Fact]
    public async Task UseIdempotency_AfterUncertainOutcome_RetryGets409_UntilResolved()
    {
        var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();

        var uncertain = await TestHttp.PostAsync(client, "/api/charges?simulate-uncertain=true", tenant, key, Body);
        var retry = await TestHttp.PostAsync(client, "/api/charges", tenant, key, Body);

        Assert.Equal(HttpStatusCode.InternalServerError, uncertain.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
    }

    [Fact]
    public async Task IdempotencyContext_ReachesTheEndpoint_ThroughTheMiddleware()
    {
        // The sample endpoint takes IdempotencyContext as a parameter; the charge it stores carries the
        // tenant and key the middleware validated, not anything read from raw headers.
        var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();

        var created = await TestHttp.PostAsync(client, "/api/charges", tenant, key, Body);
        var charge = await created.Content.ReadFromJsonAsync<ChargeResponse>();

        var stored = await fixture.QueryAsync(db => db.Charges.AsNoTracking().SingleAsync(c => c.Id == charge!.ChargeId));
        Assert.Equal(tenant, stored.TenantId);
        Assert.Equal(key, stored.IdempotencyKey);
    }

    [Fact]
    public async Task OutboxWriter_WritesTheOutboxRow_InTheSameTransactionAsTheCharge()
    {
        var client = fixture.CreateClient();
        var created = await TestHttp.PostAsync(client, "/api/charges", TestHttp.NewTenant(), TestHttp.NewKey(), Body);
        var charge = await created.Content.ReadFromJsonAsync<ChargeResponse>();

        var outbox = await fixture.QueryAsync(db => db.OutboxMessages.AsNoTracking()
            .SingleAsync(m => m.AggregateType == ChargeEndpoints.AggregateType && m.AggregateId == charge!.ChargeId.ToString()));

        Assert.Equal(1, outbox.SequenceNumber);
        Assert.Equal(ChargeEndpoints.ChargeCreatedEventType, outbox.EventType);
    }

    [Fact]
    public async Task OutboxWriter_WhenTheEndpointFails_LeavesNoOutboxRow_AndNoCharge()
    {
        var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        var before = await fixture.QueryAsync(db => db.OutboxMessages.CountAsync());

        var failed = await TestHttp.PostAsync(client, "/api/charges?simulate-failure=true", tenant, TestHttp.NewKey(), Body);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(before, await fixture.QueryAsync(db => db.OutboxMessages.CountAsync()));
        Assert.Equal(0, await fixture.QueryAsync(db => db.Charges.CountAsync(c => c.TenantId == tenant)));
    }

    [Fact]
    public async Task OutboxWriter_IsResolvable_AndOnlyPersistsOnTheCallersSaveChanges()
    {
        await using var scope = fixture.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        var db = scope.ServiceProvider.GetRequiredService<IdemPipeline.Sample.Persistence.SampleDbContext>();
        var aggregateId = Guid.NewGuid().ToString();

        var id = await writer.WriteAsync(
            new OutboxEvent("Widget", aggregateId, 1, "WidgetCreated", """{"tenantId":"t"}"""), CancellationToken.None);

        // Added to the caller's unit of work, not yet saved.
        Assert.Equal(0, await fixture.QueryAsync(d => d.OutboxMessages.CountAsync(m => m.Id == id)));
        await db.SaveChangesAsync();
        Assert.Equal(1, await fixture.QueryAsync(d => d.OutboxMessages.CountAsync(m => m.Id == id)));
    }
}

/// <summary>Production-style host (API keys, no header fallback) whose tenant comes from a custom <see cref="ITenantProvider"/>.</summary>
public sealed class CustomTenantProviderFixture : IdemPipelineApiFixture
{
    public const string TenantHeader = "X-Custom-Tenant";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Security:AllowHeaderTenantFallback", "false");
        builder.UseSetting("FaultInjection:AllowSimulatedFailure", "false");
        builder.UseSetting("FaultInjection:AllowSimulatedUncertainty", "false");
        TestKeys.Apply(builder);
        builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<ITenantProvider, HeaderTenantProvider>()));
    }
}

/// <summary>Takes the tenant from a custom header, ignoring the principal's tenant claim.</summary>
public sealed class HeaderTenantProvider : ITenantProvider
{
    public string? GetTenantId(HttpContext context)
    {
        var value = context.Request.Headers[CustomTenantProviderFixture.TenantHeader].ToString().Trim();
        return value.Length == 0 ? null : value;
    }
}

public sealed class CustomTenantProviderTests(CustomTenantProviderFixture fixture) : IClassFixture<CustomTenantProviderFixture>
{
    [Fact]
    public async Task CustomProvider_SuppliesTheTenant_ForIdempotentWrites()
    {
        var client = fixture.CreateClient();
        var tenant = TestHttp.NewTenant();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/charges")
        {
            Content = JsonContent.Create(new { amount = 5m, currency = "USD" }),
        };
        request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, TestKeys.TenantA);
        request.Headers.Add(IdempotencyHeaders.IdempotencyKey, TestHttp.NewKey());
        request.Headers.Add(CustomTenantProviderFixture.TenantHeader, tenant);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
        var stored = await fixture.QueryAsync(db => db.Charges.AsNoTracking().SingleAsync(c => c.Id == charge!.ChargeId));
        Assert.Equal(tenant, stored.TenantId);
    }

    [Fact]
    public async Task CustomProvider_ReturningNull_Gives401()
    {
        var client = fixture.CreateClient();

        var response = await SecurityHttp.PostChargeAsync(client, TestKeys.TenantA, tenantHeader: null, TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>Production-style host with real keys: the admin endpoints must sit behind the configured policy.</summary>
public sealed class AdminEndpointPolicyTests(ProductionSecurityFixture fixture) : IClassFixture<ProductionSecurityFixture>
{
    public static TheoryData<string, string> AdminRoutes => new()
    {
        { "GET", "/api/audit" },
        { "GET", "/api/outbox/stuck" },
        { "POST", "/api/dlq/00000000-0000-0000-0000-000000000001/replay" },
    };

    [Theory]
    [MemberData(nameof(AdminRoutes))]
    public async Task AdminEndpoint_WithTenantKey_Returns403(string method, string path)
    {
        var response = await SecurityHttp.SendAsync(
            fixture.CreateClient(), new HttpMethod(method), path, TestKeys.TenantA, idempotencyKey: TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(AdminRoutes))]
    public async Task AdminEndpoint_WithoutKey_Returns401(string method, string path)
    {
        var response = await SecurityHttp.SendAsync(
            fixture.CreateClient(), new HttpMethod(method), path, apiKey: null, idempotencyKey: TestHttp.NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AdminEndpoint_WithAdminKey_IsServed()
    {
        var response = await SecurityHttp.SendAsync(fixture.CreateClient(), HttpMethod.Get, "/api/audit", TestKeys.Admin);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

/// <summary>Records every message the dispatcher hands to the registered <see cref="IEventPublisher"/>.</summary>
public sealed class RecordingEventPublisher : IEventPublisher
{
    public static readonly ConcurrentDictionary<Guid, int> Published = new();

    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        Published.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }
}

public sealed class CustomPublisherFixture : IdemPipelineApiFixture
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEventPublisher>();
            services.AddScoped<IEventPublisher, RecordingEventPublisher>();
        });
}

public sealed class CustomPublisherTests(CustomPublisherFixture fixture) : IClassFixture<CustomPublisherFixture>
{
    [Fact]
    public async Task Dispatcher_UsesTheRegisteredEventPublisher_AndMarksTheMessageDispatched()
    {
        var message = TestMessages.ChargeCreated();
        await fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        });

        var stored = await fixture.WaitForAsync(
            db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == message.Id),
            m => m.Status == OutboxStatus.Dispatched,
            TimeSpan.FromSeconds(10));

        Assert.Equal(OutboxStatus.Dispatched, stored.Status);
        Assert.Equal(1, RecordingEventPublisher.Published.GetValueOrDefault(message.Id));
    }
}
