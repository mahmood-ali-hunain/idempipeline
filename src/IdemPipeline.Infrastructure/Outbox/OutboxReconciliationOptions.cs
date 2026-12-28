using System.ComponentModel.DataAnnotations;

namespace IdemPipeline.Infrastructure.Outbox;

/// <summary>Bound from the "OutboxReconciliation" section and validated at startup.</summary>
public sealed class OutboxReconciliationOptions
{
    public const string SectionName = "OutboxReconciliation";

    /// <summary>Minutes between checks for stuck outbox rows.</summary>
    [Range(1, 60)]
    public int CheckIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// A Processing row is stuck when it was claimed more than StuckMultiplier × ProcessingLeaseSeconds
    /// ago. At least 2, so a row whose lease merely just expired (and is about to be re-claimed) isn't flagged.
    /// </summary>
    [Range(2, 20)]
    public int StuckMultiplier { get; set; } = 3;
}
