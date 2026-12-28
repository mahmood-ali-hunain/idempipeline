using IdemPipeline.Api.Idempotency;
using IdemPipeline.Infrastructure.Outbox;
using IdemPipeline.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace IdemPipeline.Tests.Chaos;

/// <summary>The normal host with lock_timeout cut to 1 s.</summary>
public sealed class ChaosApiFixture : IdemPipelineApiFixture
{
    public const int ChaosLockTimeoutSeconds = 1;

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseSetting($"{IdempotencyOptions.SectionName}:{nameof(IdempotencyOptions.LockTimeoutSeconds)}",
            ChaosLockTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>
/// A host whose outbox dispatcher is dead: requests commit, nothing gets published.
/// <see cref="StartFreshDispatcherHost"/> plays the restarted worker.
/// </summary>
public sealed class DeadDispatcherApiFixture : IdemPipelineApiFixture
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            // Only the dispatcher: the web server itself is also an IHostedService.
            var dispatcher = services.Where(d =>
                    d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(OutboxDispatcherBackgroundService))
                .ToList();
            foreach (var descriptor in dispatcher)
            {
                services.Remove(descriptor);
            }
        });

    /// <summary>A second host on the same database, with a brand-new dispatcher. Started before it returns.</summary>
    public WebApplicationFactory<Program> StartFreshDispatcherHost()
    {
        var host = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddHostedService<OutboxDispatcherBackgroundService>()));
        _ = host.Services;
        return host;
    }
}
