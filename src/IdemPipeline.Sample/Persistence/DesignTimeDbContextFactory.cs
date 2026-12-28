using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace IdemPipeline.Sample.Persistence;

/// <summary>
/// Used only by `dotnet ef` tooling, so migrations can be created without booting the API host.
/// Override the connection with the IDEMPIPELINE_POSTGRES environment variable.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<SampleDbContext>
{
    private const string LocalDevConnection =
        "Host=localhost;Port=5432;Database=idempipeline;Username=idempipeline;Password=idempipeline";

    public SampleDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("IDEMPIPELINE_POSTGRES") ?? LocalDevConnection;
        var options = new DbContextOptionsBuilder<SampleDbContext>().UseNpgsql(connectionString).Options;
        return new SampleDbContext(options);
    }
}
