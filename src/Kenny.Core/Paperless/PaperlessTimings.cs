namespace Kenny.Core.Paperless;

/// <summary>Timeouts and retries of Paperless requests (docs/paperless-import-notes.md). Tests pass shorter ones.</summary>
public sealed record PaperlessTimings
{
    /// <summary>Attempts for reads and other repeatable requests; together the waits come to about a minute.</summary>
    public int Attempts { get; init; } = 6;

    /// <summary>First wait before a retry; it doubles, plus up to half of it as jitter.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
