using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace IdemPipeline.Infrastructure.Telemetry;

/// <summary>
/// IdemPipeline's meter and activity source, both named "IdemPipeline" (the Api registers them with
/// OpenTelemetry). Tags stay low-cardinality: never a tenant id, key or message id.
/// </summary>
public static class IdemPipelineMetrics
{
    public const string Name = "IdemPipeline";

    public static readonly Meter Meter = new(Name);

    /// <summary>Spans for work that has no HTTP request around it (the dispatcher).</summary>
    public static readonly ActivitySource ActivitySource = new(Name);

    /// <summary>POST/PATCH requests that passed header validation and entered the idempotency path.</summary>
    public static readonly Counter<long> IdempotencyRequests =
        Meter.CreateCounter<long>("idempipeline.idempotency.requests", description: "Requests entering the idempotency path.");

    /// <summary>Duplicates answered from storage (200 replay).</summary>
    public static readonly Counter<long> IdempotencyDuplicates =
        Meter.CreateCounter<long>("idempipeline.idempotency.duplicates", description: "Duplicate requests answered with the stored response.");

    /// <summary>409 (in progress / lock timeout) and 422 (key reused with another payload). Tag: reason.</summary>
    public static readonly Counter<long> IdempotencyConflicts =
        Meter.CreateCounter<long>("idempipeline.idempotency.conflicts", description: "Idempotency 409/422 responses.");

    public static readonly Counter<long> OutboxDispatched =
        Meter.CreateCounter<long>("idempipeline.outbox.dispatched", description: "Outbox messages published.");

    public static readonly Counter<long> OutboxDeadLettered =
        Meter.CreateCounter<long>("idempipeline.outbox.dead_lettered", description: "Outbox messages that ran out of attempts.");

    public static readonly Counter<long> DlqReplays =
        Meter.CreateCounter<long>("idempipeline.dlq.replays", description: "Dead letters sent back through the normal path.");

    private static long _outboxStuck;

    /// <summary>
    /// Stuck Processing rows as of the latest reconciliation check: a point-in-time level, so a gauge, not a
    /// counter (a row that stays stuck is not counted again on every check). Reads 0 until the first check.
    /// Updated through <see cref="SetOutboxStuck"/>.
    /// </summary>
    public static readonly ObservableGauge<long> OutboxStuckCount =
        Meter.CreateObservableGauge<long>(
            "idempipeline.outbox.stuck",
            () => Volatile.Read(ref _outboxStuck),
            description: "Outbox rows currently stuck in Processing past their lease (set each reconciliation check).");

    /// <summary>Sets the stuck-row gauge to the current count (replaces the previous value; call every check, including with 0).</summary>
    public static void SetOutboxStuck(long count)
    {
        Volatile.Write(ref _outboxStuck, count);
        PrometheusMirrors.OutboxStuck.Set(count);
    }

    /// <summary>Commit-to-publish delay, measured when a message is dispatched.</summary>
    public static readonly Histogram<double> OutboxLagSeconds =
        Meter.CreateHistogram<double>("idempipeline.outbox.lag", unit: "s", description: "Time from outbox commit to publish.");

    private static int _prometheusBridgeStarted;

    /// <summary>
    /// Starts mirroring the five most important counters above into <see cref="PrometheusMirrors"/> (served at
    /// GET /metrics). A <see cref="MeterListener"/> increments the Prometheus counter on every measurement of
    /// its System.Diagnostics.Metrics twin, so every existing <c>.Add(...)</c> call site feeds both without
    /// being edited. Tags are dropped on the Prometheus side (the mirrors are unlabelled totals).
    ///
    /// Also stops prometheus-net's default meter adapter from re-exporting the "IdemPipeline" meter, so each
    /// counter appears once in /metrics. Other meters (ASP.NET Core, runtime) are still exported by it.
    /// Safe to call more than once (test hosts run Program repeatedly in one process); only the first call acts.
    /// </summary>
    public static void StartPrometheusBridge()
    {
        if (Interlocked.Exchange(ref _prometheusBridgeStarted, 1) == 1)
        {
            return;
        }

        Prometheus.Metrics.ConfigureMeterAdapter(o => o.InstrumentFilterPredicate = i => i.Meter.Name != Name);

        // Touch the gauge so it is registered (and shows 0) from startup, before the first reconciliation check.
        PrometheusMirrors.OutboxStuck.Set(Volatile.Read(ref _outboxStuck));

        var mirrors = new Dictionary<Instrument, Prometheus.Counter>
        {
            [IdempotencyRequests] = PrometheusMirrors.IdempotencyRequests,
            [IdempotencyDuplicates] = PrometheusMirrors.IdempotencyDuplicates,
            [OutboxDispatched] = PrometheusMirrors.OutboxDispatched,
            [OutboxDeadLettered] = PrometheusMirrors.OutboxDeadLettered,
            [DlqReplays] = PrometheusMirrors.DlqReplays,
        };

        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (mirrors.TryGetValue(instrument, out var counter))
                {
                    l.EnableMeasurementEvents(instrument, counter);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, state) => ((Prometheus.Counter)state!).Inc(value));
        // A started listener is rooted by the runtime's list of active listeners; no field needed.
        listener.Start();
    }

    /// <summary>
    /// Prometheus twins of the counters above, registered in prometheus-net's default registry.
    /// Fed by <see cref="StartPrometheusBridge"/>; don't increment them directly, or they'd count twice.
    /// </summary>
    public static class PrometheusMirrors
    {
        public static readonly Prometheus.Counter IdempotencyRequests = Prometheus.Metrics.CreateCounter(
            "idempipeline_idempotency_requests_total", "Requests entering the idempotency path.");

        public static readonly Prometheus.Counter IdempotencyDuplicates = Prometheus.Metrics.CreateCounter(
            "idempipeline_idempotency_duplicates_total", "Duplicate requests answered with the stored response.");

        public static readonly Prometheus.Counter OutboxDispatched = Prometheus.Metrics.CreateCounter(
            "idempipeline_outbox_dispatched_total", "Outbox messages published.");

        public static readonly Prometheus.Counter OutboxDeadLettered = Prometheus.Metrics.CreateCounter(
            "idempipeline_outbox_deadlettered_total", "Outbox messages that ran out of attempts.");

        public static readonly Prometheus.Counter DlqReplays = Prometheus.Metrics.CreateCounter(
            "idempipeline_dlq_replays_total", "Dead letters sent back through the normal path.");

        /// <summary>Set directly by <see cref="SetOutboxStuck"/> (a gauge has no counter-style listener bridge).</summary>
        public static readonly Prometheus.Gauge OutboxStuck = Prometheus.Metrics.CreateGauge(
            "idempipeline_outbox_stuck", "Outbox rows currently stuck in Processing past their lease.");
    }
}
