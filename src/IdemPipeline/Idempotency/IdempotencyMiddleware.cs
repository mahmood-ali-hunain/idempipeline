using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IdemPipeline.Security;
using IdemPipeline.Idempotency;
using IdemPipeline.Persistence;
using IdemPipeline.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Idempotency;

/// <summary>
/// Makes POST/PATCH endpoints idempotent per (X-Tenant-Id, Idempotency-Key).
///
/// The key row, the endpoint's business effect and its outbox row are written in ONE database
/// transaction on the scoped <typeparamref name="TDbContext"/>. The unique index on (TenantId, Key)
/// decides which concurrent duplicate wins; losers get 23505 and a 409. There is no check-then-act:
/// the fast-path lookup below only serves already-committed results and never grants ownership.
/// </summary>
public sealed partial class IdempotencyMiddleware<TDbContext>(
    RequestDelegate next,
    IOptions<IdemPipelineOptions> options,
    ILogger<IdempotencyMiddleware<TDbContext>> logger)
    where TDbContext : DbContext
{
    /// <summary>Seconds a 409 tells the client to wait before retrying with the same key.</summary>
    private const string RetryAfterSeconds = "1";

    private const string BeforeEffectSavepoint = "idempotency_before_effect";

    // e.g. "5000ms". Comes from validated configuration, never from the request.
    private readonly string _lockTimeout = $"{options.Value.LockTimeoutSeconds * 1000}ms";

    public async Task InvokeAsync(HttpContext context, TDbContext db, TimeProvider clock)
    {
        // Only POST/PATCH on a matched endpoint are guarded. Unmatched routes fall through to 404/405.
        if (!(HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method))
            || context.GetEndpoint() is null)
        {
            await next(context);
            return;
        }

        var cancellationToken = context.RequestAborted;

        // Tenant comes from the authenticated principal (never from a header); 401/403/400 before any DB work.
        if (!TenantContext.TryRead(context, out var tenantId, out var tenantProblem))
        {
            await tenantProblem!.ExecuteAsync(context);
            return;
        }

        if (!TryReadKey(context.Request, out var key, out var headerError))
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Missing or invalid idempotency headers", headerError);
            return;
        }

        // Endpoints bind this (IdempotencyContext.BindAsync) instead of reading raw headers.
        context.Features.Set(new IdempotencyContext(tenantId, key));

        IdemPipelineMetrics.IdempotencyRequests.Add(1);
        var requestHash = await ComputeRequestHashAsync(context.Request, cancellationToken);

        // ---- Fast path: serve an already-committed result. Read-only; never decides ownership. ----
        var existing = await db.Set<IdempotencyKey>()
            .AsNoTracking()
            .Where(k => k.TenantId == tenantId && k.Key == key)
            .Select(k => new { k.Status, k.RequestHash, k.ResponseJson })
            .SingleOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            if (existing.RequestHash != requestHash)
            {
                RecordConflict("payload_mismatch");
                await WriteProblemAsync(context, StatusCodes.Status422UnprocessableEntity, "Idempotency key reused",
                    "This Idempotency-Key was already used with a different request.");
                return;
            }

            if (existing.Status == IdempotencyStatus.Completed)
            {
                IdemPipelineMetrics.IdempotencyDuplicates.Add(1);
                await WriteReplayAsync(context, existing.ResponseJson, cancellationToken);
                return;
            }

            if (existing.Status == IdempotencyStatus.Uncertain)
            {
                // No Retry-After: waiting doesn't help. An operator must resolve the key first.
                RecordConflict("uncertain");
                await WriteProblemAsync(context, StatusCodes.Status409Conflict, "Previous attempt uncertain",
                    "Previous attempt uncertain. Reconcile before retrying.",
                    new Dictionary<string, object?> { ["idempotencyKey"] = key });
                return;
            }

            RecordConflict("in_progress");
            await WriteInProgressConflictAsync(context);
            return;
        }

        // ---- Slow path: the unique index decides who owns this key. ----
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Transaction-local lock_timeout (is_local = true is SET LOCAL), so a duplicate blocked on the
        // unique index gives up instead of waiting as long as the winner runs. SET can't take a bind
        // parameter, set_config can: ExecuteSqlAsync turns the interpolation into $1.
        await db.Database.ExecuteSqlAsync($"SELECT set_config('lock_timeout', {_lockTimeout}, true)", cancellationToken);

        var keyRow = new IdempotencyKey(tenantId, key, requestHash, clock.GetUtcNow());
        db.Set<IdempotencyKey>().Add(keyRow);

        try
        {
            // A concurrent duplicate blocks here on the unique index until the winner commits or rolls back.
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex.IsUniqueViolation())
        {
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            LogLostRace(logger);
            RecordConflict("lost_race");
            await WriteInProgressConflictAsync(context);
            return;
        }
        catch (Exception ex) when (ex.IsLockTimeout())
        {
            // The winner is still running. Nothing of ours was written; the client retries with the same key.
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            LogLockTimeout(logger);
            RecordConflict("lock_timeout");
            await WriteInProgressConflictAsync(context);
            return;
        }

        // Everything after this point is the endpoint's local effect (business rows + outbox row).
        // An uncertain outcome rolls back to here: the key row survives, the local effect doesn't.
        await transaction.CreateSavepointAsync(BeforeEffectSavepoint, cancellationToken);

        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        var uncertain = false;

        try
        {
            await next(context);

            if (IsSuccessStatusCode(context.Response.StatusCode))
            {
                // Endpoint responses are JSON; ResponseJson is jsonb, so a non-JSON 2xx body would fail the
                // commit below and roll everything back (safe, but the endpoint would be unusable).
                keyRow.Complete(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);

                // Commit BEFORE the client sees anything: success is never reported for an uncommitted effect.
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                // Non-2xx: undo the key row and any partial effect, so the same key can be retried.
                await transaction.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
            }
        }
        catch (UncertainOutcomeException)
        {
            // Discard the endpoint's local writes (they'd otherwise commit a charge + publish an event for
            // an operation nobody knows the outcome of, and "not-applied" + retry would then double-apply),
            // but keep the key row and commit it as Uncertain so retries are blocked until reconciled.
            await transaction.RollbackToSavepointAsync(BeforeEffectSavepoint, CancellationToken.None);
            db.ChangeTracker.Clear();
            db.Set<IdempotencyKey>().Attach(keyRow);
            keyRow.MarkUncertain(clock.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            LogUncertainOutcome(logger);
            uncertain = true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        if (uncertain)
        {
            context.Response.Clear();
            await WriteProblemAsync(context, StatusCodes.Status500InternalServerError, "Uncertain outcome",
                "The operation may have had an external side effect. Reconcile before retrying.",
                new Dictionary<string, object?> { ["idempotencyKey"] = key });
            return;
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(originalBody, cancellationToken);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex ValidKeyPattern();

    private static bool TryReadKey(HttpRequest request, out string key, out string error)
    {
        key = request.Headers[IdempotencyHeaders.IdempotencyKey].ToString().Trim();

        error = key.Length == 0
            ? $"The '{IdempotencyHeaders.IdempotencyKey}' header is required."
            : !ValidKeyPattern().IsMatch(key)
                ? $"The '{IdempotencyHeaders.IdempotencyKey}' header must be 1-128 characters of A-Z, a-z, 0-9, '_' or '-'."
                : string.Empty;

        return error.Length == 0;
    }
    /// <summary>SHA-256 over method, path and body. Leaves the body rewound so the endpoint can read it.</summary>
    private static async Task<string> ComputeRequestHashAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.Path}\n"));

        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            hash.AppendData(chunk, 0, read);
        }

        request.Body.Position = 0;
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task WriteReplayAsync(HttpContext context, string? responseJson, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers[IdempotencyHeaders.Replayed] = "true";
        if (responseJson is not null)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(responseJson, cancellationToken);
        }
    }

    private static Task WriteInProgressConflictAsync(HttpContext context)
    {
        context.Response.Headers.RetryAfter = RetryAfterSeconds;
        return WriteProblemAsync(context, StatusCodes.Status409Conflict, "Request in progress",
            "A request with this Idempotency-Key is in progress. Retry later with the same key.");
    }

    // RFC 9457 problem+json for every non-2xx the middleware itself produces.
    private static Task WriteProblemAsync(
        HttpContext context, int statusCode, string title, string detail, IDictionary<string, object?>? extensions = null) =>
        Results.Problem(statusCode: statusCode, title: title, detail: detail, extensions: extensions).ExecuteAsync(context);

    private static bool IsSuccessStatusCode(int statusCode) => statusCode is >= 200 and <= 299;

    private static void RecordConflict(string reason) =>
        IdemPipelineMetrics.IdempotencyConflicts.Add(1, new KeyValuePair<string, object?>("reason", reason));

    // Debug only, and without the key or body (never log those at Info).
    [LoggerMessage(Level = LogLevel.Debug, Message = "Concurrent duplicate lost the idempotency-key insert race; returning 409.")]
    private static partial void LogLostRace(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Duplicate hit lock_timeout waiting on the idempotency-key insert; returning 409.")]
    private static partial void LogLockTimeout(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Endpoint reported an uncertain outcome; local writes discarded, key marked Uncertain and committed.")]
    private static partial void LogUncertainOutcome(ILogger logger);
}

