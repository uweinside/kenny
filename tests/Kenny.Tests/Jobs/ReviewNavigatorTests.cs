using Kenny.Core.Jobs;

namespace Kenny.Tests.Jobs;

public sealed class ReviewNavigatorTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static ReviewDraft Valid(string title) => new() { Title = title, Date = "2024-03-01" };

    [Fact]
    public async Task Next_review_follows_the_queue_order_and_wraps_around_so_a_skipped_review_comes_back()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        var second = await kenny.SeedReviewAsync(Valid("Zweite"));
        var third = await kenny.SeedReviewAsync(Valid("Dritte"));
        await AddFailedAsync(kenny);

        var position = await kenny.Navigator.PositionAsync(second, Ct);

        Assert.Equal(new ReviewQueuePosition(2, 3, third, 1), position);
        Assert.Equal(second, await kenny.Navigator.NextAfterAsync(first, Ct));
        Assert.Equal(first, await kenny.Navigator.NextAfterAsync(third, Ct));
    }

    [Fact]
    public async Task Only_review_has_no_next_review()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var only = await kenny.SeedReviewAsync(Valid("Einzige"));

        Assert.Null(await kenny.Navigator.NextAfterAsync(only, Ct));
        Assert.Equal(new ReviewQueuePosition(1, 1, null, 0), await kenny.Navigator.PositionAsync(only, Ct));
    }

    [Fact]
    public async Task Skip_commits_the_latest_draft_even_if_incomplete_and_leaves_the_job_in_review()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        var second = await kenny.SeedReviewAsync(Valid("Zweite"));
        var draft = await kenny.Drafts.GetAsync(first, Ct);
        Assert.NotNull(draft);
        draft.Title = " ";

        var step = await kenny.Navigator.SkipAsync(first, draft, Ct);

        Assert.Equal(new ReviewQueueStep(ReviewQueueOutcome.Advanced, second), step);
        Assert.Equal(" ", (await kenny.Drafts.GetAsync(first, Ct))?.Title);
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(first, Ct))?.State);
    }

    [Fact]
    public async Task Accept_and_next_accepts_only_the_current_job_and_carries_on_after_its_place()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        var second = await kenny.SeedReviewAsync(Valid("Zweite"));
        var third = await kenny.SeedReviewAsync(Valid("Dritte"));
        var draft = await kenny.Drafts.GetAsync(second, Ct);
        Assert.NotNull(draft);
        draft.Title = "Zweite, geprüft";

        var step = await kenny.Navigator.AcceptAndNextAsync(second, draft, "erika", Ct);

        // The accepted job left the queue; the next one after its place is the third, not the skipped first.
        Assert.Equal(new ReviewQueueStep(ReviewQueueOutcome.Advanced, third), step);
        var accepted = await kenny.Store.GetAsync(second, Ct);
        Assert.Equal(JobState.Done, accepted?.State);
        Assert.Equal("erika", accepted?.ReviewedBy);
        Assert.Equal("Zweite, geprüft", (await kenny.Drafts.GetAsync(second, Ct))?.Title);
        // No auto-accept: the next reviews are only named, never accepted.
        foreach (var waiting in new[] { first, third })
        {
            var job = await kenny.Store.GetAsync(waiting, Ct);
            Assert.Equal(JobState.Review, job?.State);
            Assert.Null(job?.Reviewed);
        }
        Assert.Equal(first, await kenny.Navigator.NextAfterAsync(third, Ct));
    }

    [Fact]
    public async Task Accept_and_next_on_the_last_review_finishes_the_queue()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var only = await kenny.SeedReviewAsync(Valid("Einzige"));
        var draft = await kenny.Drafts.GetAsync(only, Ct);
        Assert.NotNull(draft);

        var step = await kenny.Navigator.AcceptAndNextAsync(only, draft, "erika", Ct);

        Assert.Equal(ReviewQueueOutcome.Finished, step.Outcome);
        Assert.True(step.CanLeave);
        Assert.Equal(JobState.Done, (await kenny.Store.GetAsync(only, Ct))?.State);
    }

    [Fact]
    public async Task Validation_problem_blocks_accept_and_next_and_keeps_the_edits()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        await kenny.SeedReviewAsync(Valid("Zweite"));
        var draft = await kenny.Drafts.GetAsync(first, Ct);
        Assert.NotNull(draft);
        draft.Title = "";
        draft.Summary = "Neue Notiz";

        var step = await kenny.Navigator.AcceptAndNextAsync(first, draft, "erika", Ct);

        Assert.Equal(ReviewQueueOutcome.Invalid, step.Outcome);
        Assert.False(step.CanLeave);
        Assert.Null(step.NextId);
        Assert.Contains(step.Problems ?? [], p => p.Kind == DraftProblemKind.TitleMissing);
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(first, Ct))?.State);
        Assert.Equal("Neue Notiz", (await kenny.Drafts.GetAsync(first, Ct))?.Summary);
    }

    [Fact]
    public async Task Stale_revision_blocks_accept_and_next_and_skip_without_losing_either_version()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        await kenny.SeedReviewAsync(Valid("Zweite"));
        var stale = await kenny.Drafts.GetAsync(first, Ct);
        var newer = await kenny.Drafts.GetAsync(first, Ct);
        Assert.NotNull(stale);
        Assert.NotNull(newer);
        newer.Title = "Anderer Browser";
        Assert.Equal(DraftSaveStatus.Saved, (await kenny.Drafts.SaveAsync(first, newer, Ct)).Status);
        stale.Title = "Dieser Browser";

        var accept = await kenny.Navigator.AcceptAndNextAsync(first, stale, "erika", Ct);
        var skip = await kenny.Navigator.SkipAsync(first, stale, Ct);

        Assert.Equal(ReviewQueueOutcome.Conflict, accept.Outcome);
        Assert.Equal(ReviewQueueOutcome.Conflict, skip.Outcome);
        Assert.Null(skip.NextId);
        Assert.Equal("Dieser Browser", stale.Title);
        Assert.Equal("Anderer Browser", (await kenny.Drafts.GetAsync(first, Ct))?.Title);
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(first, Ct))?.State);
    }

    [Fact]
    public async Task Failed_save_blocks_accept_and_next_and_skip_and_keeps_the_edits()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        await kenny.SeedReviewAsync(Valid("Zweite"));
        var draft = await kenny.Drafts.GetAsync(first, Ct);
        Assert.NotNull(draft);
        // A folder where the draft file belongs makes every write fail.
        kenny.Folders.Remove(first, JobFolders.ReviewDraft);
        Directory.CreateDirectory(kenny.Folders.File(first, JobFolders.ReviewDraft));
        draft.Revision = 0;
        draft.Title = "Ungespeichert";

        var accept = await kenny.Navigator.AcceptAndNextAsync(first, draft, "erika", Ct);
        var skip = await kenny.Navigator.SkipAsync(first, draft, Ct);

        Assert.Equal(ReviewQueueOutcome.SaveFailed, accept.Outcome);
        Assert.Equal(ReviewQueueOutcome.SaveFailed, skip.Outcome);
        Assert.Equal("Ungespeichert", draft.Title);
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(first, Ct))?.State);
    }

    [Fact]
    public async Task Preload_reads_the_next_review_without_accepting_it_and_refresh_follows_other_browsers()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var first = await kenny.SeedReviewAsync(Valid("Erste"));
        var second = await kenny.SeedReviewAsync(Valid("Zweite"), mistralText: "Synthetischer Text");

        var preloaded = await kenny.Navigator.PreloadNextAsync(first, Ct);

        Assert.NotNull(preloaded);
        Assert.Equal(second, preloaded.Job.Id);
        Assert.Equal("Zweite", preloaded.Draft.Title);
        Assert.Equal("Synthetischer Text", preloaded.MistralText);
        Assert.Equal(DraftSaveStatus.Saved, preloaded.DraftStatus);
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(second, Ct))?.State);
        Assert.Same(preloaded.Draft, (await kenny.Navigator.RefreshAsync(preloaded, Ct))?.Draft);

        var elsewhere = await kenny.Drafts.GetAsync(second, Ct);
        Assert.NotNull(elsewhere);
        elsewhere.Title = "Anderswo geändert";
        await kenny.Drafts.SaveAsync(second, elsewhere, Ct);
        Assert.Equal("Anderswo geändert", (await kenny.Navigator.RefreshAsync(preloaded, Ct))?.Draft.Title);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(second, "max", Ct));
        Assert.Null(await kenny.Navigator.RefreshAsync(preloaded, Ct));
    }

    [Fact]
    public async Task Preload_without_a_next_review_is_empty()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var only = await kenny.SeedReviewAsync(Valid("Einzige"));

        Assert.Null(await kenny.Navigator.PreloadNextAsync(only, Ct));
    }

    static Task<Job> AddFailedAsync(JobHarness kenny) =>
        kenny.Store.AddAsync(new Job
        {
            Id = JobFolders.NewId(),
            User = "tester",
            Scanner = JobHarness.ScannerName,
            Preset = JobHarness.PageByPage,
            State = JobState.Failed,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);
}
