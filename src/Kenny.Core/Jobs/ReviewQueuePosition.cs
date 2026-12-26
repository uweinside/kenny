namespace Kenny.Core.Jobs;

/// <summary>Where a job stands in the review queue, for the queue bar and the keyboard actions.</summary>
/// <param name="Index">The 1-based place of the job among the ready reviews, or null when it is not ready for review.</param>
/// <param name="Count">How many reviews are ready, the job included.</param>
/// <param name="NextId">The next eligible review after this job, or null when there is none.</param>
/// <param name="RecoveryCount">Jobs that need a recovery action (failed processing, interrupted scans).</param>
public sealed record ReviewQueuePosition(int? Index, int Count, string? NextId, int RecoveryCount);
