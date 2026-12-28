using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.CompilerServices;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Persistence;
using IdemPipeline.Pruning;
using IdemPipeline.Sample.Persistence;
using IdemPipeline.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace IdemPipeline.Tests.Library;

/// <summary>
/// What a package consumer sees: option validation at startup, production guards, the EF model extension.
/// None of these need a database or Docker.
/// </summary>
public sealed class LibraryConfigurationTests
{
    private static HostApplicationBuilder NewBuilder()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDbContext<SampleDbContext>(o => o.UseNpgsql("Host=unused;Database=unused"));
        return builder;
    }

    [Fact]
    public async Task AddIdemPipeline_LockTimeoutZero_FailsAtStartup()
    {
        // 0 would mean "wait forever" in PostgreSQL; the host must refuse to start instead.
        var builder = NewBuilder();
        builder.Services.AddIdemPipeline<SampleDbContext>(o => o.LockTimeoutSeconds = 0);
        using var host = builder.Build();

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(nameof(IdemPipelineOptions.LockTimeoutSeconds), ex.Message);
    }

    [Fact]
    public async Task AddIdemPipelineOutbox_BatchSizeZero_FailsAtStartup()
    {
        var builder = NewBuilder();
        builder.Services.AddIdemPipeline<SampleDbContext>();
        builder.Services.AddIdemPipelineOutbox(o => o.BatchSize = 0);
        using var host = builder.Build();

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(nameof(OutboxDispatcherOptions.BatchSize), ex.Message);
    }

    [Fact]
    public async Task AddIdemPipelinePruning_ZeroInterval_FailsAtStartup()
    {
        var builder = NewBuilder();
        builder.Services.AddIdemPipeline<SampleDbContext>();
        builder.Services.AddIdemPipelinePruning(o => o.RunIntervalHours = 0);
        using var host = builder.Build();

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(nameof(PruningOptions.RunIntervalHours), ex.Message);
    }

    [Fact]
    public async Task AddIdemPipelineReconciliation_StuckMultiplierBelowTwo_FailsAtStartup()
    {
        var builder = NewBuilder();
        builder.Services.AddIdemPipeline<SampleDbContext>();
        builder.Services.AddIdemPipelineReconciliation(o => o.StuckMultiplier = 1);
        using var host = builder.Build();

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(nameof(OutboxReconciliationOptions.StuckMultiplier), ex.Message);
    }

    [Fact]
    public void AddIdemPipeline_WithDefaults_ResolvesValidatedOptions()
    {
        var builder = NewBuilder();
        builder.Services.AddIdemPipeline<SampleDbContext>();
        builder.Services.AddIdemPipelineOutbox();
        using var host = builder.Build();

        Assert.Equal(5, host.Services.GetRequiredService<IOptions<IdemPipelineOptions>>().Value.LockTimeoutSeconds);
        Assert.Equal(50, host.Services.GetRequiredService<IOptions<OutboxDispatcherOptions>>().Value.BatchSize);
        Assert.IsType<ClaimsTenantProvider>(host.Services.GetRequiredService<ITenantProvider>());
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static SecurityOptions ValidSecurity() => new()
    {
        ApiKeys = [new ApiKeyEntry { KeyId = "k", KeyHash = ApiKeyHasher.Hash("raw"), TenantId = "t", Role = SecurityRoles.Admin }],
    };

    private static IHostEnvironment Env(string name) => new FakeEnvironment(name);

    [Fact]
    public void StartupGuards_Production_FaultInjectionFlag_Throws()
    {
        var config = Config(("ConnectionStrings:Postgres", "Host=db;Password=real-secret"), ("Flags:Chaos", "true"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => StartupGuards.Validate(Env("Production"), config, ValidSecurity(), ["Flags:Chaos"]));

        Assert.Contains("Flags:Chaos", ex.Message);
    }

    [Fact]
    public void StartupGuards_Production_HeaderTenantFallback_Throws()
    {
        var security = ValidSecurity();
        security.AllowHeaderTenantFallback = true;
        var config = Config(("ConnectionStrings:Postgres", "Host=db;Password=real-secret"));

        var ex = Assert.Throws<InvalidOperationException>(() => StartupGuards.Validate(Env("Production"), config, security));

        Assert.Contains("AllowHeaderTenantFallback", ex.Message);
    }

    [Fact]
    public void StartupGuards_Production_SafeConfiguration_Passes_AndDevelopmentIsNotGuarded()
    {
        var safe = Config(("ConnectionStrings:Postgres", "Host=db;Password=real-secret"), ("Flags:Chaos", "false"));
        StartupGuards.Validate(Env("Production"), safe, ValidSecurity(), ["Flags:Chaos"]);

        var unsafeConfig = Config(("Flags:Chaos", "true"));
        var security = new SecurityOptions { AllowHeaderTenantFallback = true };
        StartupGuards.Validate(Env("Development"), unsafeConfig, security, ["Flags:Chaos"]);
    }

    [Fact]
    public void ApplyIdemPipeline_RegistersAllLibraryEntities_WithTheUniqueIndexes()
    {
        var options = new DbContextOptionsBuilder<SampleDbContext>().UseNpgsql("Host=unused;Database=unused").Options;
        using var db = new SampleDbContext(options);

        string[] tables = ["IdempotencyKeys", "OutboxMessages", "InboxMessages", "AggregateSequences", "DeadLetterMessages", "AuditLogs"];
        var mapped = db.Model.GetEntityTypes().Select(e => e.GetTableName()).ToHashSet();
        Assert.All(tables, t => Assert.Contains(t, mapped));

        // The unique index IS the concurrency primitive: (TenantId, Key) for keys, (ConsumerName, MessageId) for the inbox.
        var keyType = db.Model.GetEntityTypes().Single(e => e.GetTableName() == "IdempotencyKeys");
        Assert.Contains(keyType.GetIndexes(), i => i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(["TenantId", "Key"]));
        var inboxType = db.Model.GetEntityTypes().Single(e => e.GetTableName() == "InboxMessages");
        Assert.Contains(inboxType.GetIndexes(), i => i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(["ConsumerName", "MessageId"]));
    }

    [Fact]
    public void Library_ExposesNoInternals_ToTheSampleOrTests()
    {
        // The sample and the tests compile against the public surface only. If this fails, someone opened
        // the library's internals to them, and the "consumer-facing API" claim stops being checked.
        var friends = typeof(IdemPipelineDefaults).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>().ToList();

        Assert.Empty(friends);
        var sampleReferences = typeof(SampleDbContext).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.Contains("IdemPipeline", sampleReferences);
        Assert.DoesNotContain("IdemPipeline.Domain", sampleReferences);
        Assert.DoesNotContain("IdemPipeline.Infrastructure", sampleReferences);
    }

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
