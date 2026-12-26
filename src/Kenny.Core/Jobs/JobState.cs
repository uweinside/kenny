namespace Kenny.Core.Jobs;

/// <summary>Where a job is in its lifecycle (docs/design.md, "Job lifecycle").</summary>
public enum JobState
{
    Scanning,
    Processing,
    Review,

    /// <summary>Accepted in the review; the job folder is kept for the archive (decision 24).</summary>
    Done,
    Failed,
    Cancelled,
}
