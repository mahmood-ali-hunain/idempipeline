using System.Net.Http.Json;
using IdemPipeline.Api.Idempotency;

namespace IdemPipeline.Tests.Infrastructure;

public static class TestHttp
{
    public static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    public static string NewKey() => $"key-{Guid.NewGuid():N}";

    /// <summary>POST with the idempotency headers (either may be null to leave it out) and an optional JSON body.</summary>
    public static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string path, string? tenant, string? key, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = body is null ? null : JsonContent.Create(body),
        };

        if (tenant is not null)
        {
            request.Headers.Add(IdempotencyHeaders.TenantId, tenant);
        }

        if (key is not null)
        {
            request.Headers.Add(IdempotencyHeaders.IdempotencyKey, key);
        }

        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (tenant is not null)
        {
            request.Headers.Add(IdempotencyHeaders.TenantId, tenant);
        }

        return await client.SendAsync(request);
    }
}
