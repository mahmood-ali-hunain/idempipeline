using IdemPipeline;
using IdemPipeline.Health;
using IdemPipeline.Idempotency;
using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using IdemPipeline.Persistence;
using IdemPipeline.Pruning;
using IdemPipeline.Sample.Charges;
using IdemPipeline.Sample.Consumers;
using IdemPipeline.Sample.Notifications;
using IdemPipeline.Sample.Persistence;
using IdemPipeline.Sample.Refunds;
using IdemPipeline.Security;
using IdemPipeline.Telemetry;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Prometheus;

// Before anything touches prometheus-net's default registry: mirror the key IdemPipeline counters into
// Prometheus counters for GET /metrics (and keep the default meter adapter from exporting them twice).
IdemPipelineMetrics.StartPrometheusBridge();

var builder = WebApplication.CreateBuilder(args);

// ---- Security configuration + startup guards (fail fast, before anything listens) ----
builder.Services.AddOptions<SecurityOptions>()
    .Bind(builder.Configuration.GetSection(SecurityOptions.SectionName));
var securityOptions = builder.Configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();
// The sample's own fault-injection flags are refused in Production alongside the library's checks.
StartupGuards.Validate(
    builder.Environment,
    builder.Configuration,
    securityOptions,
    [ChargeEndpoints.AllowSimulatedFailureSetting, ChargeEndpoints.AllowSimulatedUncertaintySetting]);

// Kestrel request limits (no effect on the in-memory test server).
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 32 * 1024;
    k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
    k.Limits.MaxRequestLineSize = 8 * 1024;
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
builder.Services.AddIdemPipelineSecurity();
builder.Services.AddIdemPipelineRateLimiting(o => builder.Configuration.GetSection(RateLimitingOptions.SectionName).Bind(o));

// CORS only when origins are configured. Empty list = no CORS headers at all. Never AllowAnyOrigin, never credentials.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()?
    .Where(o => !string.IsNullOrWhiteSpace(o)).ToArray() ?? [];
if (corsOrigins.Length > 0)
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
        .WithOrigins(corsOrigins)
        .WithMethods("GET", "POST", "PATCH")
        .WithHeaders("X-Api-Key", "Idempotency-Key", "X-Tenant-Id", "Content-Type")));
}

// Every log line carries the current TraceId/SpanId (HTTP request, or the dispatcher's per-message span)
// as a scope, without touching individual message templates.
builder.Logging.Configure(o => o.ActivityTrackingOptions = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId);
builder.Logging.AddSimpleConsole(o => o.IncludeScopes = true);

builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);
// The sample's DbContext. The connection string is read when the context is first created, so test hosts can
// override configuration after Program runs. No retrying execution strategy: it is incompatible with the
// user-initiated transactions the idempotency middleware relies on.
builder.Services.AddDbContext<SampleDbContext>((sp, options) =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString(IdemPipelineDefaults.PostgresConnectionName)
        ?? throw new InvalidOperationException($"Connection string '{IdemPipelineDefaults.PostgresConnectionName}' is not configured.");
    options.UseNpgsql(connectionString);
});

// Every IdemPipeline option is bound from configuration and validated at startup (fail fast).
// LockTimeoutSeconds = 0 would mean "wait forever" in PostgreSQL, for example.
builder.Services.AddIdemPipeline<SampleDbContext>(o => builder.Configuration.GetSection(IdemPipelineOptions.SectionName).Bind(o));
builder.Services.AddIdemPipelineOutbox(o => builder.Configuration.GetSection(OutboxDispatcherOptions.SectionName).Bind(o));
builder.Services.AddIdemPipelineInbox();
builder.Services.AddIdemPipelineDlq();
builder.Services.AddIdemPipelineReconciliation(o => builder.Configuration.GetSection(OutboxReconciliationOptions.SectionName).Bind(o));
builder.Services.AddIdemPipelinePruning(o => builder.Configuration.GetSection(PruningOptions.SectionName).Bind(o));

// The sample's in-process consumers; both receive every message through the inbox + ordering checks.
builder.Services.AddScoped<IInboxConsumer, SampleAuditConsumer>();
builder.Services.AddScoped<IInboxConsumer, NotificationConsumer>();

var openTelemetry = builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m
        .AddAspNetCoreInstrumentation()
        .AddRuntimeInstrumentation()
        .AddMeter(IdemPipelineMetrics.Name))
    .WithTracing(t => t
        .AddAspNetCoreInstrumentation()
        .AddNpgsql()
        .AddSource(IdemPipelineMetrics.Name));

// Export only when a collector is configured (standard OTEL_EXPORTER_OTLP_ENDPOINT variable).
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
{
    openTelemetry.UseOtlpExporter();
}

builder.Services.AddIdemPipelineHealthChecks();

var app = builder.Build();

if (securityOptions.AllowHeaderTenantFallback)
{
    // Production never gets here (StartupGuards throws). Loud on purpose: this mode trusts X-Tenant-Id.
    app.Logger.LogWarning("Security:AllowHeaderTenantFallback is ON: requests without X-Api-Key are trusted on X-Tenant-Id. Development/Testing only.");
}

if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.MigrateAsync();
}

// Outermost: turns unhandled exceptions into a 500 problem response. The idempotency middleware
// has already rolled back by the time an exception reaches here.
app.UseExceptionHandler();

var edgeHardening = !app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing");
if (edgeHardening)
{
    app.UseForwardedHeaders();
    app.UseHttpsRedirection();
}

app.UseMiddleware<SecurityHeadersMiddleware>();

// Routing first so auth, rate limiting and the idempotency middleware can see which endpoint matched.
app.UseRouting();

if (corsOrigins.Length > 0)
{
    app.UseCors();
}

// Prometheus HTTP request metrics. Before auth, so 401/403/429 answers are counted too.
app.UseHttpMetrics();

// Order matters: authentication BEFORE the idempotency middleware, which reads the tenant from the principal.
// The rate limiter sits BEFORE authorization, so requests that authorization rejects (401/403) still count
// against the per-IP limit instead of short-circuiting past it.
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseIdempotency<SampleDbContext>();

// Liveness: the process answers. Readiness: Postgres reachable and the outbox isn't backing up.
// Degraded still answers 200 (JSON "status": "Degraded"); Unhealthy answers 503. Bodies are JSON, see HealthResponseWriter.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = HealthResponseWriter.WriteLiveAsync,
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteReadyAsync,
});

app.MapChargeEndpoints();
app.MapRefundEndpoints();

// DLQ list/replay, uncertain-key resolve, outbox stuck view, audit log.
app.MapIdemPipelineAdminEndpoints(o => o.RequireAuthorizationPolicy = AuthPolicies.Admin);

// GET /metrics in Prometheus text format. Anonymous unless Security:RequireAuthForMetrics is true (then Admin only).
var metrics = app.MapMetrics();
if (securityOptions.RequireAuthForMetrics)
{
    metrics.RequireAuthorization(AuthPolicies.Admin);
}

await app.RunAsync();

// Exposes Program to WebApplicationFactory<Program> in the test project.
public partial class Program { }
