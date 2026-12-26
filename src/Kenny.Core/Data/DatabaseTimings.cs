namespace Kenny.Core.Data;

/// <summary>Waits of the database start-up check. Tests pass shorter ones.</summary>
public sealed record DatabaseTimings
{
    /// <summary>How long Kenny waits for the database at start; Compose starts both together.</summary>
    public TimeSpan StartupWait { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
}
