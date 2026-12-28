using IdemPipeline.Api.Charges;
using IdemPipeline.Api.Idempotency;
using IdemPipeline.Infrastructure;
using IdemPipeline.Infrastructure.Outbox;
using IdemPipeline.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace IdemPipeline.Tests.Infrastructure;

/// <summary>
/// One real PostgreSQL 16 container + one in-memory API host, shared by every test in a class.
/// Tests isolate themselves with a unique tenant id, so no database reset is needed between them.
/// Subclass and override <see cref="ConfigureWebHost"/> for a host with different services or settings.
/// </summary>
public class IdemPipelineApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

    /// <summary>Short, so the lock_timeout test doesn't wait the production default of 5 s.</summary>
    public const int LockTimeoutSeconds = 2;

    /// <summary>Fast polling so dispatcher tests don't wait the production default of 5 s.</summary>
    public const int DispatcherPollIntervalSeconds = 1;

    private WebApplicationFactory<Program>? _factory;

    public WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("Fixture is not initialized.");

    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        // Migrate before the host starts, so the dispatcher's first poll finds the tables.
        var dbOptions = new DbContextOptionsBuilder<IdemPipelineDbContext>().UseNpgsql(ConnectionString).Options;
        await using (var db = new IdemPipelineDbContext(dbOptions))
        {
            await db.Database.MigrateAsync();
        }

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // "Testing" skips the Development-only startup migration; the fixture migrated above.
            builder.UseEnvironment("Testing");
            builder.UseSetting($"ConnectionStrings:{DependencyInjection.PostgresConnectionName}", ConnectionString);
            builder.UseSetting(ChargeEndpoints.AllowSimulatedFailureSetting, "true");
            builder.UseSetting(ChargeEndpoints.AllowSimulatedUncertaintySetting, "true");
            // Dev/Testing convenience: existing tests identify the tenant with X-Tenant-Id. Security tests turn this off.
            builder.UseSetting("Security:AllowHeaderTenantFallback", "true");
            builder.UseSetting($"{IdempotencyOptions.SectionName}:{nameof(IdempotencyOptions.LockTimeoutSeconds)}",
                LockTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting($"{OutboxDispatcherOptions.SectionName}:{nameof(OutboxDispatcherOptions.PollIntervalSeconds)}",
                DispatcherPollIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ConfigureWebHost(builder);
        });

        // Starts the host (and its dispatcher) now rather than on first use.
        _ = _factory.Services;
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _postgres.DisposeAsync();
    }

    /// <summary>Hook for subclasses: runs after the base settings, so its settings win.</summary>
    protected virtual void ConfigureWebHost(IWebHostBuilder builder)
    {
    }

    public HttpClient CreateClient() => Factory.CreateClient();

    /// <summary>A fresh DbContext in its own scope, for tests that must hold a transaction open.</summary>
    public AsyncServiceScope CreateScope() => Factory.Services.CreateAsyncScope();

    /// <summary>Runs a query on a fresh DbContext, outside any request.</summary>
    public async Task<T> QueryAsync<T>(Func<IdemPipelineDbContext, Task<T>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<IdemPipelineDbContext>());
    }

    /// <summary>Runs a write on a fresh DbContext, outside any request.</summary>
    public async Task ExecuteAsync(Func<IdemPipelineDbContext, Task> action)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<IdemPipelineDbContext>());
    }

    /// <summary>
    /// Polls <paramref name="query"/> until <paramref name="condition"/> holds or <paramref name="timeout"/>
    /// passes. Returns the last value read either way, so the caller's asserts show what was seen.
    /// </summary>
    public async Task<T> WaitForAsync<T>(Func<IdemPipelineDbContext, Task<T>> query, Func<T, bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var value = await QueryAsync(query);
            if (condition(value) || DateTime.UtcNow >= deadline)
            {
                return value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
    }
}
