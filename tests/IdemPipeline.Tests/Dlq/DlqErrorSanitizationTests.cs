using System.Net;
using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Tests.Infrastructure;

namespace IdemPipeline.Tests.Dlq;

public sealed class DlqErrorSanitizationTests(IdemPipelineApiFixture fixture) : IClassFixture<IdemPipelineApiFixture>
{
    private const string Secret = "Host=db.internal.example;Password=hunter2";

    [Fact]
    public async Task TenantDlqList_ReturnsErrorCodeAndGenericMessage_NotTheRawException()
    {
        var tenant = TestHttp.NewTenant();
        var outbox = TestMessages.ChargeCreated(tenantId: tenant);
        outbox.RecordFailure(DateTimeOffset.UtcNow, maxAttempts: 1, _ => TimeSpan.Zero);
        var deadLetter = new DeadLetterMessage(
            DeadLetterMessage.OutboxSource, outbox.Id, tenant, outbox.AggregateType, outbox.AggregateId, outbox.SequenceNumber,
            consumerName: null, DeadLetterMessage.MaxAttemptsExceeded, $"Npgsql.NpgsqlException: could not connect ({Secret})",
            outbox.Payload, DateTimeOffset.UtcNow);
        await fixture.ExecuteAsync(async db =>
        {
            db.OutboxMessages.Add(outbox);
            db.DeadLetterMessages.Add(deadLetter);
            await db.SaveChangesAsync();
        });

        using var client = fixture.CreateClient();
        using var response = await TestHttp.GetAsync(client, "/api/dlq", tenant);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(DeadLetterMessage.MaxAttemptsExceeded, body);
        Assert.Contains("Processing failed", body);
        Assert.DoesNotContain("db.internal", body);
        Assert.DoesNotContain("hunter2", body);
        Assert.DoesNotContain("NpgsqlException", body);
    }
}
