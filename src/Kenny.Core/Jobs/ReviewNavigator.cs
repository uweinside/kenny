using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Tags;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Jobs;

/// <summary>
/// The review queue (docs/design.md, "Review queue"): the ready reviews in a fixed order, moving on only after the browser's
/// latest draft is committed, and loading the next review ahead of time. Nothing here accepts a job on its own; acceptance
/// always follows a person's <c>Accept &amp; next</c>.
/// </summary>
public sealed partial class ReviewNavigator(
    JobStore store,
    JobProcessor processor,
    JobFolders folders,
    ReviewDrafts drafts,
    ArchiveContextProvider contexts,
    TagStore tags,
    JobRunner runner,
    ILogger<ReviewNavigator> logger)
{
    /// <summary>The job's place among the ready reviews and the review that follows it.</summary>
    public async Task<ReviewQueuePosition> PositionAsync(string jobId, CancellationToken cancellationToken)
    {
        var ready = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var recovery = await store.FindAsync(
            j => j.State == JobState.Failed || (j.State == JobState.Scanning && j.ScanProblem != null),
            cancellationToken).ConfigureAwait(false);
        var index = ready.FindIndex(j => j.Id == jobId);
        var current = index >= 0 ? ready[index] : await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return new ReviewQueuePosition(index >= 0 ? index + 1 : null, ready.Count, NextAfter(ready, current, jobId), recovery.Count);
    }

    /// <summary>
    /// The next eligible review after the job: the next ready one in queue order (oldest first), wrapping around to the
    /// start, so a skipped review comes back. The job itself is never its own next review.
    /// </summary>
    public async Task<string?> NextAfterAsync(string jobId, CancellationToken cancellationToken)
    {
        var ready = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var current = ready.Find(j => j.Id == jobId) ?? await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return NextAfter(ready, current, jobId);
    }

    /// <summary>Reads everything the review screen shows for a job in review, or null when the job is not in review.</summary>
    public async Task<ReviewSnapshot?> OpenAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is not { State: JobState.Review })
            return null;
        var pages = await processor.PagesAsync(jobId, cancellationToken).ConfigureAwait(false) ?? [];
        var embedded = await folders.ReadTextAsync(jobId, JobFolders.EmbeddedText, cancellationToken).ConfigureAwait(false);
        var tesseract = await folders.ReadTextAsync(jobId, JobFolders.TesseractText, cancellationToken).ConfigureAwait(false);
        var mistral = await folders.ReadTextAsync(jobId, JobFolders.MistralText, cancellationToken).ConfigureAwait(false);
        var proposal = await processor.ProposalAsync(jobId, cancellationToken).ConfigureAwait(false);
        var (draft, save) = await drafts.OpenAsync(jobId, cancellationToken).ConfigureAwait(false);
        var tagNames = await tags.NamesAsync(cancellationToken).ConfigureAwait(false);
        return new ReviewSnapshot(job, pages, embedded, tesseract, mistral, proposal, contexts.Get(), tagNames, draft, save.Status);
    }

    /// <summary>
    /// Loads the review after this job ahead of time, so opening it needs no file reads. A problem only costs the head
    /// start: it is logged and the next review opens the usual way.
    /// </summary>
    public async Task<ReviewSnapshot?> PreloadNextAsync(string jobId, CancellationToken cancellationToken)
    {
        if (await NextAfterAsync(jobId, cancellationToken).ConfigureAwait(false) is not { } next)
            return null;
        try
        {
            return await OpenAsync(next, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            LogPreloadFailed(next, ex);
            return null;
        }
    }

    /// <summary>
    /// Brings a preloaded review up to date before it is shown: null when the job left the review meanwhile, and the
    /// stored draft when another browser saved a newer revision since the preload.
    /// </summary>
    public async Task<ReviewSnapshot?> RefreshAsync(ReviewSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var job = await store.GetAsync(snapshot.Job.Id, cancellationToken).ConfigureAwait(false);
        if (job is not { State: JobState.Review })
            return null;
        var stored = await drafts.GetAsync(job.Id, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return null;
        // A tagging run may have ended since the preload.
        if (job.Updated != snapshot.Job.Updated)
            snapshot = snapshot with { Proposal = await processor.ProposalAsync(job.Id, cancellationToken).ConfigureAwait(false) };
        return stored.Revision == snapshot.Draft.Revision
            ? snapshot with { Job = job }
            : snapshot with { Job = job, Draft = stored, DraftStatus = DraftSaveStatus.Saved };
    }

    /// <summary>
    /// Commits the browser's draft and names the next review, leaving this job in review for later. The draft need not
    /// be valid to be skipped, but it must be saved: a failed save or a stale revision blocks moving on.
    /// </summary>
    public async Task<ReviewQueueStep> SkipAsync(string jobId, ReviewDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (await CommitAsync(jobId, draft, cancellationToken).ConfigureAwait(false) is { } blocked)
            return blocked;
        return await NextStepAsync(jobId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Commits the browser's draft, checks it, accepts exactly that revision for the reviewer and names the next review.
    /// Any failure (save, stale revision, validation, a refused acceptance) leaves the job in review with the browser's edits.
    /// </summary>
    public async Task<ReviewQueueStep> AcceptAndNextAsync(string jobId, ReviewDraft draft, string reviewer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrEmpty(reviewer);
        if (await CommitAsync(jobId, draft, cancellationToken).ConfigureAwait(false) is { } blocked)
            return blocked;
        var problems = ReviewDrafts.Validate(draft, contexts.Get());
        if (problems.Count > 0)
            return Blocked(jobId, new ReviewQueueStep(ReviewQueueOutcome.Invalid, Problems: problems));
        var result = await runner.AcceptAsync(jobId, reviewer, draft.Revision, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            JobCommandResult.Accepted => await NextStepAsync(jobId, cancellationToken).ConfigureAwait(false),
            JobCommandResult.StaleDraft => Blocked(jobId, new ReviewQueueStep(ReviewQueueOutcome.Conflict, Command: result)),
            JobCommandResult.InvalidDraft => Blocked(jobId, new ReviewQueueStep(
                ReviewQueueOutcome.Invalid, Problems: ReviewDrafts.Validate(draft, contexts.Get()), Command: result)),
            _ => Blocked(jobId, new ReviewQueueStep(ReviewQueueOutcome.Refused, Command: result)),
        };
    }

    async Task<ReviewQueueStep?> CommitAsync(string jobId, ReviewDraft draft, CancellationToken cancellationToken)
    {
        var save = await drafts.SaveAsync(jobId, draft, cancellationToken).ConfigureAwait(false);
        return save.Status switch
        {
            DraftSaveStatus.Saved => null,
            DraftSaveStatus.Conflict => Blocked(jobId, new ReviewQueueStep(ReviewQueueOutcome.Conflict)),
            _ => Blocked(jobId, new ReviewQueueStep(ReviewQueueOutcome.SaveFailed)),
        };
    }

    async Task<ReviewQueueStep> NextStepAsync(string jobId, CancellationToken cancellationToken) =>
        await NextAfterAsync(jobId, cancellationToken).ConfigureAwait(false) is { } next
            ? new ReviewQueueStep(ReviewQueueOutcome.Advanced, next)
            : new ReviewQueueStep(ReviewQueueOutcome.Finished);

    ReviewQueueStep Blocked(string jobId, ReviewQueueStep step)
    {
        LogBlocked(jobId, step.Outcome);
        return step;
    }

    async Task<List<Job>> ReadyAsync(CancellationToken cancellationToken)
    {
        var ready = await store.FindAsync(j => j.State == JobState.Review, cancellationToken).ConfigureAwait(false);
        return [.. ready.Order(QueueOrder.Instance)];
    }

    static string? NextAfter(List<Job> ready, Job? current, string currentId)
    {
        var others = ready.Where(j => j.Id != currentId).ToList();
        if (others.Count == 0)
            return null;
        // A job that left the review (just accepted) keeps its place in the order, so the queue carries on after it.
        var later = current is null ? null : others.Find(j => QueueOrder.Instance.Compare(j, current) > 0);
        return (later ?? others[0]).Id;
    }

    /// <summary>Oldest first, then by ID, the same order as the inbox's ready list.</summary>
    sealed class QueueOrder : IComparer<Job>
    {
        public static readonly QueueOrder Instance = new();

        public int Compare(Job? x, Job? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;
            var created = x.Created.CompareTo(y.Created);
            return created != 0 ? created : string.CompareOrdinal(x.Id, y.Id);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Review queue did not move on from job {JobId}: {Outcome}")]
    partial void LogBlocked(string jobId, ReviewQueueOutcome outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not preload the review of job {JobId}")]
    partial void LogPreloadFailed(string jobId, Exception exception);
}
