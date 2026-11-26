using ImageToolkit.Domain.Enums;

namespace ImageToolkit.Domain.Models;

public sealed record BatchSummary(
    BatchRunState State,
    int Total,
    int Completed,
    int Unmet,
    int Failed,
    int Cancelled)
{
    /// <summary>Number of input entries pulled, including queued entries at cancellation.</summary>
    public int Enumerated { get; init; } = Total;

    /// <summary>
    /// Whether Total describes the complete input. Otherwise Total and Cancelled cover
    /// only enumerated entries; unseen entries remain unknown.
    /// </summary>
    public bool IsTotalKnown { get; init; } = true;
}
