namespace Kenny.Core.Jobs;

/// <summary>Classifies persisted jobs for the shared activity inbox and resume actions.</summary>
public sealed class JobInbox(JobStore store)
{
    public async Task<JobInboxSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        var jobs = await store.FindAsync(j => j.State != JobState.Cancelled, cancellationToken).ConfigureAwait(false);
        var ready = jobs.Where(j => j.State == JobState.Review)
            .OrderBy(j => j.Created)
            .ThenBy(j => j.Id, StringComparer.Ordinal)
            .ToList();
        var recovery = jobs.Where(IsRecovery)
            .OrderByDescending(j => j.Updated)
            .ThenBy(j => j.Id, StringComparer.Ordinal)
            .ToList();
        var working = jobs.Where(IsWorking)
            .OrderBy(j => j.Created)
            .ThenBy(j => j.Id, StringComparer.Ordinal)
            .ToList();
        var history = jobs.Where(j => j.State == JobState.Done)
            .OrderByDescending(j => j.Reviewed ?? j.Updated)
            .ThenBy(j => j.Id, StringComparer.Ordinal)
            .ToList();
        return new JobInboxSnapshot(ready, working, recovery, history);
    }

    static bool IsRecovery(Job job) =>
        job.State == JobState.Failed || job is { State: JobState.Scanning, ScanProblem: not null };

    static bool IsWorking(Job job) =>
        job.State is (JobState.Processing or JobState.Scanning) && !IsRecovery(job);
}
