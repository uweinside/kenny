using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Tests.Data;

namespace Kenny.Tests.Jobs;

public sealed class JobInboxTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Inbox_separates_ready_working_recovery_and_history_and_selects_the_oldest_review()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var store = new JobStore(database, new JobEvents(), TimeProvider.System);
        var inbox = new JobInbox(store);
        var created = DateTimeOffset.UtcNow;
        var olderReview = await AddAsync(store, JobState.Review, created.AddMinutes(-5));
        var newerReview = await AddAsync(store, JobState.Review, created.AddMinutes(-1));
        var scanning = await AddAsync(store, JobState.Scanning, created.AddMinutes(-4));
        var processing = await AddAsync(store, JobState.Processing, created.AddMinutes(-3));
        var failed = await AddAsync(store, JobState.Failed, created.AddMinutes(-2));
        var interrupted = await AddAsync(store, JobState.Scanning, created.AddMinutes(-1), ScanProblem.Interrupted);
        var done = await AddAsync(store, JobState.Done, created);
        await AddAsync(store, JobState.Cancelled, created);

        var result = await inbox.GetAsync(Ct);

        Assert.Equal([olderReview.Id, newerReview.Id], result.Ready.Select(j => j.Id));
        Assert.Equal([scanning.Id, processing.Id], result.Working.Select(j => j.Id));
        Assert.Equal([interrupted.Id, failed.Id], result.Recovery.Select(j => j.Id));
        Assert.Equal(done.Id, Assert.Single(result.History).Id);
        Assert.Equal(olderReview.Id, result.NextId);
        Assert.Equal(4, result.NeedsYouCount);
    }

    static Task<Job> AddAsync(JobStore store, JobState state, DateTimeOffset time, ScanProblem? scanProblem = null) =>
        store.AddAsync(new Job
        {
            Id = JobFolders.NewId(),
            User = "tester",
            Scanner = "Synthetic scanner",
            Preset = "page-by-page",
            State = state,
            ScanProblem = scanProblem,
            Created = time,
            Updated = time,
            Reviewed = state == JobState.Done ? time : null,
        }, Ct);
}
