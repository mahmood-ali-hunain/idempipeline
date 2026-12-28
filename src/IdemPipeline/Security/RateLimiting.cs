using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Security;

public static class RateLimitPolicies
{
    public const string TenantWrite = "tenant-write";
    public const string Admin = "admin";
}

public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Global default: requests per minute per remote IP.</summary>
    [Range(1, 10_000_000)]
    public int GlobalPerIpPerMinute { get; set; } = 200;

    /// <summary>Tenant writes: sustained tokens per minute (token bucket), partitioned by tenant_id.</summary>
    [Range(1, 10_000_000)]
    public int TenantWriteTokensPerMinute { get; set; } = 100;

    /// <summary>Tenant writes: bucket size (burst).</summary>
    [Range(1, 10_000_000)]
    public int TenantWriteBurst { get; set; } = 20;

    /// <summary>Admin endpoints: requests per minute (fixed window), partitioned by key_id.</summary>
    [Range(1, 10_000_000)]
    public int AdminPerMinute { get; set; } = 30;
}

public static class RateLimitingExtensions
{
    public static IServiceCollection AddIdemPipelineRateLimiting(this IServiceCollection services, Action<RateLimitingOptions>? configure = null)
    {
        var rateOptions = services.AddOptions<RateLimitingOptions>();
        if (configure is not null)
        {
            rateOptions.Configure(configure);
        }

        rateOptions.ValidateDataAnnotations().ValidateOnStart();

        // Registers the rate limiter services UseRateLimiter() verifies; the real config is the options below.
        services.AddRateLimiter(_ => { });

        // Options are read when the limiter is configured (resolved from the built provider), so test overrides apply.
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<RateLimitingOptions>>((limiter, o) =>
        {
            var cfg = o.Value;
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = cfg.GlobalPerIpPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }));

            // Replenish in steps of at least 100 ms so very high configured rates don't mean a hot timer.
            var period = TimeSpan.FromMilliseconds(Math.Max(100, 60_000.0 / cfg.TenantWriteTokensPerMinute));
            var tokensPerPeriod = (int)Math.Max(1, Math.Ceiling(cfg.TenantWriteTokensPerMinute * period.TotalMinutes));

            limiter.AddPolicy(RateLimitPolicies.TenantWrite, ctx =>
                RateLimitPartition.GetTokenBucketLimiter(
                    ctx.User.FindFirst(SecurityClaims.TenantId)?.Value ?? "no-tenant",
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = cfg.TenantWriteBurst,
                        TokensPerPeriod = tokensPerPeriod,
                        ReplenishmentPeriod = period,
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    }));

            limiter.AddPolicy(RateLimitPolicies.Admin, ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ctx.User.FindFirst(SecurityClaims.KeyId)?.Value ?? "no-key",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = cfg.AdminPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }));

            limiter.OnRejected = async (context, cancellationToken) =>
            {
                var retryAfterSeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                    : 60;
                context.HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                await Results.Problem(
                        statusCode: StatusCodes.Status429TooManyRequests,
                        title: "Too many requests",
                        detail: "Rate limit exceeded. Retry after the number of seconds in the Retry-After header.")
                    .ExecuteAsync(context.HttpContext);
            };
        });

        return services;
    }
}

