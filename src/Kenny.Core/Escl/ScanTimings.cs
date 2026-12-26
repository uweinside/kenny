namespace Kenny.Core.Escl;

/// <summary>Waits of the scan flow (docs/design.md, "Error cases"). Tests pass shorter ones.</summary>
public sealed record ScanTimings
{
    /// <summary>How long a busy scanner is waited for before the scan is refused.</summary>
    public TimeSpan BusyWait { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan BusyPoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>A job without a new page for this long is cancelled.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>First wait after <c>503</c> on <c>NextDocument</c>; it doubles up to <see cref="PagePollMax"/>.</summary>
    public TimeSpan PagePollInitial { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan PagePollMax { get; init; } = TimeSpan.FromSeconds(2);
}
