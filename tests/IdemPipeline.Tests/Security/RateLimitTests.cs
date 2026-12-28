using System.Net;
using IdemPipeline.Tests.Infrastructure;

namespace IdemPipeline.Tests.Security;

public sealed class RateLimitTests(RateLimitFixture fixture) : IClassFixture<RateLimitFixture>
{
    [Fact]
    [Trait("Category", "RateLimit")]
    public async Task TenantWrites_BeyondTheBurst_Return429WithRetryAfter()
    {
        var tenant = TestHttp.NewTenant();
        using var client = fixture.CreateClient();

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? rejected = null;
        for (var i = 0; i < RateLimitFixture.Burst + 3; i++)
        {
            var response = await TestHttp.PostAsync(client, "/api/charges", tenant, TestHttp.NewKey(), new { amount = 5m, currency = "USD" });
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                rejected ??= response;
            }
            else
            {
                response.Dispose();
            }
        }

        using (rejected)
        {
            Assert.NotNull(rejected);
            Assert.True(rejected.Headers.Contains("Retry-After"));
            Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        }

        Assert.Equal(RateLimitFixture.Burst, statuses.Count(s => s == HttpStatusCode.Created));

        // Another tenant has its own bucket.
        using var other = await TestHttp.PostAsync(client, "/api/charges", TestHttp.NewTenant(), TestHttp.NewKey(), new { amount = 5m, currency = "USD" });
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
    }
}

/// <summary>The per-IP limiter runs before authorization, so rejected (401) requests count against it.</summary>
public sealed class FailedAuthRateLimitTests(BadKeyFloodFixture fixture) : IClassFixture<BadKeyFloodFixture>
{
    [Fact]
    [Trait("Category", "RateLimit")]
    public async Task InvalidApiKeys_AreRateLimitedByIp_AfterTheBudget()
    {
        using var client = fixture.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < BadKeyFloodFixture.PerIpPerMinute + 4; i++)
        {
            using var response = await SecurityHttp.SendAsync(client, HttpMethod.Get, "/api/charges", apiKey: $"not-a-real-key-{i}");
            statuses.Add(response.StatusCode);
        }

        // The first PerIpPerMinute attempts reach authorization and are refused; the rest never get that far.
        Assert.All(statuses.Take(BadKeyFloodFixture.PerIpPerMinute), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.All(statuses.Skip(BadKeyFloodFixture.PerIpPerMinute), s => Assert.Equal(HttpStatusCode.TooManyRequests, s));
    }
}
