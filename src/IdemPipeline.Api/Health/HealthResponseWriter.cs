using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace IdemPipeline.Api.Health;

/// <summary>JSON bodies for the health endpoints. Status codes are untouched: Healthy/Degraded 200, Unhealthy 503.</summary>
public static class HealthResponseWriter
{
    public const string LoggerCategory = "IdemPipeline.Health";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // "duration" is formatted like 00:00:00.002.
    private sealed record CheckEntry(string Name, string Status, string Duration);

    private sealed record ReadyBody(string Status, IReadOnlyList<CheckEntry> Checks);

    private sealed record LiveBody(string Status);

    /// <summary>
    /// <c>{ "status": "Healthy", "checks": [ { "name", "status", "duration" } ] }</c>, statuses as strings.
    /// The body carries no description, data or exception text: a failing check is logged here (server side)
    /// and the client sees only the generic status.
    /// </summary>
    public static Task WriteReadyAsync(HttpContext context, HealthReport report)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);

        var checks = new List<CheckEntry>(report.Entries.Count);
        foreach (var (name, entry) in report.Entries)
        {
            if (entry.Status != HealthStatus.Healthy)
            {
                // The exception, if any, was already logged by the health check service; log the verdict once more here
                // with the check's own description (counts and the like, never request data).
                logger.LogWarning(entry.Exception, "Health check {CheckName} is {Status}: {Description}", name, entry.Status, entry.Description);
            }

            checks.Add(new CheckEntry(name, entry.Status.ToString(), FormatDuration(entry.Duration)));
        }

        return WriteJsonAsync(context, new ReadyBody(report.Status.ToString(), checks));
    }

    /// <summary>Liveness runs no checks: if this code answers, the process is alive.</summary>
    public static Task WriteLiveAsync(HttpContext context, HealthReport _) =>
        WriteJsonAsync(context, new LiveBody("alive"));

    private static string FormatDuration(TimeSpan duration) => duration.ToString(@"hh\:mm\:ss\.fff");

    private static Task WriteJsonAsync<T>(HttpContext context, T body)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(JsonSerializer.Serialize(body, Json), context.RequestAborted);
    }
}
