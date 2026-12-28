using System.Net;
using System.Net.Http.Json;
using IdemPipeline.Sample.Charges;
using IdemPipeline.Sample.Refunds;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemPipeline.Tests.Idempotency;

public sealed class RefundIdempotencyTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    [Fact]
    public async Task TenConcurrentIdenticalRefunds_OnlyOneRefund_OneOutboxRow_OneKeyRow()
    {
        var tenant = TestHttp.NewTenant();
        var key = TestHttp.NewKey();
        using var client = fixture.CreateClient();

        // Refunds are validated against a real charge of the same tenant.
        using var chargeResponse = await TestHttp.PostAsync(client, "/api/charges", tenant, TestHttp.NewKey(),
            new { amount = 20m, currency = "USD" });
        Assert.Equal(HttpStatusCode.Created, chargeResponse.StatusCode);
        var charge = await chargeResponse.Content.ReadFromJsonAsync<ChargeResponse>();
        var body = new { chargeId = charge!.ChargeId, amount = 5.25m, currency = "USD" };

        // A shared start gate so all 10 requests leave as close to the same instant as possible.
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                return await TestHttp.PostAsync(client, "/api/refunds", tenant, key, body);
            }))
            .ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(requests);

        try
        {
            Assert.All(responses.Select(r => r.StatusCode),
                s => Assert.Contains(s, new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict }));
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.Created);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }

        var refunds = await fixture.QueryAsync(db =>
            db.Refunds.Where(r => r.TenantId == tenant && r.IdempotencyKey == key).ToListAsync());
        var refund = Assert.Single(refunds);

        var outbox = await fixture.QueryAsync(db => db.OutboxMessages
            .Where(m => m.AggregateType == RefundEndpoints.AggregateType && m.AggregateId == refund.Id.ToString())
            .ToListAsync());
        var outboxRow = Assert.Single(outbox);
        Assert.Equal(RefundEndpoints.RefundCreatedEventType, outboxRow.EventType);
        Assert.Equal(1, outboxRow.SequenceNumber);

        Assert.Equal(1, await fixture.QueryAsync(db =>
            db.IdempotencyKeys.CountAsync(k => k.TenantId == tenant && k.Key == key)));
    }
}
