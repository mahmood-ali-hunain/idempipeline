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
