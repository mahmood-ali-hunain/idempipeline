namespace IdemPipeline.Api.Idempotency;

/// <summary>
/// The tenant and key of the current idempotent request, placed in <see cref="HttpContext.Features"/>
/// by <see cref="IdempotencyMiddleware"/>. Endpoints take it as a parameter and never read the raw headers.
/// </summary>
public sealed record IdempotencyContext(string TenantId, string Key)
{
    // Minimal API custom binding: resolves the parameter from the feature the middleware set.
    public static ValueTask<IdempotencyContext?> BindAsync(HttpContext context) =>
        ValueTask.FromResult(context.Features.Get<IdempotencyContext>());
}
