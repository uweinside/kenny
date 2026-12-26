namespace Kenny.Core.Jobs;

/// <summary>The job groups shown in Kenny's global activity inbox.</summary>
public sealed record JobInboxSnapshot(
    IReadOnlyList<Job> Ready,
    IReadOnlyList<Job> Working,
    IReadOnlyList<Job> Recovery,
    IReadOnlyList<Job> History)
{
    /// <summary>The oldest review-ready job, so the next review is deterministic.</summary>
    public Job? Next => Ready.Count > 0 ? Ready[0] : null;

    /// <summary>The next ready job's stable ID for consumers that only need a resume link.</summary>
    public string? NextId => Next?.Id;

    /// <summary>Work that needs a person: a review or a recovery action.</summary>
    public int NeedsYouCount => Ready.Count + Recovery.Count;
}
