namespace Kenny.Core.Archive;

/// <summary>
/// A file or job folder that a garbage collection committed to remove. The record outlives a failed or interrupted
/// deletion, so the next run finishes it; only recorded items are ever deleted.
/// </summary>
public sealed class PendingRemoval
{
    public long Id { get; init; }
    public required PendingRemovalKind Kind { get; init; }

    /// <summary>A lowercase SHA-256 for a blob, a job ID for a job folder.</summary>
    public required string Key { get; init; }

    public DateTimeOffset Recorded { get; init; }
}
