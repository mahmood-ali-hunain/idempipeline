using System.Text.Json;
using IdemPipeline.Domain.DeadLetter;
using IdemPipeline.Domain.Idempotency;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace IdemPipeline.Infrastructure.DeadLetter;

/// <summary>Writes dead-letter rows idempotently, on the caller's connection and transaction (if any).</summary>
public static class DeadLetterWriter
{
    /// <summary>
    /// Upserts on (SourceType, SourceMessageId) with ON CONFLICT, so a duplicate never aborts the
    /// caller's transaction. An open (unreplayed) row is left as is. A row that was already
    /// replayed is RE-OPENED: the message failed again after its replay and must not vanish into
    /// a "replayed" row nobody looks at (invariant #5: never silently dropped).
    /// Every value is a bind parameter.
    /// </summary>
    /// <returns>1 if a row was inserted or re-opened, 0 if an open row already existed.</returns>
    public static Task<int> UpsertAsync(IdemPipelineDbContext db, DeadLetterMessage d, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(d);

        // These three can be null. A bare null reaches Npgsql with no type ("DbType could not be inferred"),
        // so each one gets an explicitly typed parameter. EF Core names the unnamed parameters itself.
        var tenantId = TypedNullable(d.TenantId, NpgsqlDbType.Text);
        var sequenceNumber = TypedNullable(d.SequenceNumber, NpgsqlDbType.Bigint);
        var consumerName = TypedNullable(d.ConsumerName, NpgsqlDbType.Text);

        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO "DeadLetterMessages"
                ("Id", "SourceType", "SourceMessageId", "TenantId", "AggregateType", "AggregateId", "SequenceNumber",
                 "ConsumerName", "ErrorCode", "ErrorMessage", "Payload", "DeadLetteredAt", "ReplayedAt", "ReplayClaimedAt")
            VALUES
                ({d.Id}, {d.SourceType}, {d.SourceMessageId}, {tenantId}, {d.AggregateType}, {d.AggregateId}, {sequenceNumber},
                 {consumerName}, {d.ErrorCode}, {d.ErrorMessage}, CAST({d.Payload} AS jsonb), {d.DeadLetteredAt}, NULL, NULL)
            ON CONFLICT ("SourceType", "SourceMessageId") DO UPDATE SET
                "ConsumerName" = EXCLUDED."ConsumerName",
                "ErrorCode" = EXCLUDED."ErrorCode",
                "ErrorMessage" = EXCLUDED."ErrorMessage",
                "DeadLetteredAt" = EXCLUDED."DeadLetteredAt",
                "ReplayedAt" = NULL,
                "ReplayClaimedAt" = NULL
            WHERE "DeadLetterMessages"."ReplayedAt" IS NOT NULL
            """, ct);
    }

    // A fresh parameter per call: a DbParameter can belong to only one command.
    private static NpgsqlParameter TypedNullable(object? value, NpgsqlDbType type) =>
        new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };

    /// <summary>The payload's top-level <c>tenantId</c> string, or null if absent, too long or not JSON.</summary>
    public static string? TryGetTenantId(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "tenantId", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    var tenantId = property.Value.GetString();
                    return tenantId is { Length: > 0 and <= IdempotencyKey.MaxTenantIdLength } ? tenantId : null;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
