namespace IdemPipeline.Idempotency;

/// <summary>
/// The tenant and key of the current idempotent request, placed in <see cref="HttpContext.Features"/>
/// by <see cref="IdempotencyMiddleware{TDbContext}"/>. Endpoints take it as a parameter and never read the raw headers.
/// </summary>
public sealed record IdempotencyContext(string TenantId, string Key)
{
    // Minimal API custom binding: resolves the parameter from the feature the middleware set.
    public static ValueTask<IdempotencyContext?> BindAsync(HttpContext context) =>
        ValueTask.FromResult(context.Features.Get<IdempotencyContext>());
}

/// <summary>Accessors and registration for the idempotency middleware.</summary>
public static class IdempotencyHttpContextExtensions
{
    /// <summary>
    /// The tenant and key the idempotency middleware validated for this request, or null when the request did not
    /// pass through it (GET, unmatched route, or the middleware is not in the pipeline).
    /// </summary>
    public static IdempotencyContext? GetIdempotencyContext(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<IdempotencyContext>();
    }

    /// <summary>
    /// Adds the idempotency middleware for <typeparamref name="TDbContext"/>. Order: routing, authentication,
    /// rate limiting, authorization, THEN this, so it sees the matched endpoint and the authenticated tenant.
    /// </summary>
    public static IApplicationBuilder UseIdempotency<TDbContext>(this IApplicationBuilder app)
        where TDbContext : Microsoft.EntityFrameworkCore.DbContext
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<IdempotencyMiddleware<TDbContext>>();
    }
}
