using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Jobs;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Ai;

public sealed class TagAnalyzerTests : IDisposable
{
    const string Ocr = "Erika Muster received invoice 4711 from Musterfirma.";
    readonly MistralMock _mistral = new();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static (int, string) Ok(object content) => (200, MistralMock.ChatAnswer(content));

    [Fact]
    public async Task Separate_task_asks_for_every_candidate_and_records_only_safe_decisions()
    {
        await using var kenny = await HarnessAsync();
        var catalog = await kenny.GetRequired<TagStore>().CatalogAsync(Ct);
        var candidates = TaggingPrompt.Candidates(catalog);
        var reply = JsonSerializer.Serialize(new
        {
            tags = candidates.Select(candidate => new
            {
                name = candidate.Name,
                tag = candidate.IsYearly ? candidate.Name.Replace(TagDefinition.YearPlaceholder, "2026") : candidate.Name,
                urteil = "nein",
                grund = "No evidence.",
                beleg = "",
            }),
        });
        _mistral.Chat(Ok(reply));

        var result = await kenny.GetRequired<TagAnalyzer>().AnalyseAsync("job", Ocr, Proposal(), Ct);

        Assert.Null(result.Problem);
        Assert.Equal(1, result.Requests);
        var request = _mistral.ChatRequests.Single().RootElement;
        var messages = request.GetProperty("messages");
        Assert.Contains("Versicherung", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Versicherung", messages[1].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, messages.GetArrayLength());
        await using var db = kenny.Database();
        var task = await db.AiTaskRuns.Include(run => run.Checks).SingleAsync(Ct);
        Assert.Equal("tag-proposal", task.Name);
        Assert.All(task.Checks.Where(check => check.Check == "tag-verdict"), check =>
            Assert.DoesNotContain(Ocr, check.Target + check.Decision + check.Reason, StringComparison.Ordinal));
        Assert.All(candidates, candidate => Assert.Contains(task.Checks, check => check.Target == candidate.Name));
    }

    [Fact]
    public async Task Missing_verdicts_are_retried_and_success_replaces_the_format_error()
    {
        await using var kenny = await HarnessAsync();
        var catalog = await kenny.GetRequired<TagStore>().CatalogAsync(Ct);
        var candidates = TaggingPrompt.Candidates(catalog);
        var first = candidates[0];
        var incomplete = JsonSerializer.Serialize(new
        {
            tags = new[] { new { name = first.Name, tag = first.Name, urteil = "nein", grund = "No.", beleg = "" } },
        });
        var complete = JsonSerializer.Serialize(new
        {
            tags = candidates.Select(candidate => new
            {
                name = candidate.Name,
                tag = candidate.IsYearly ? candidate.Name.Replace("JJJJ", "2026") : candidate.Name,
                urteil = "nein",
                grund = "No evidence.",
                beleg = "",
            }),
        });
        _mistral.Chat(Ok(incomplete), Ok(complete));

        var result = await kenny.GetRequired<TagAnalyzer>().AnalyseAsync("job", Ocr, Proposal(), Ct);

        Assert.Null(result.Problem);
        Assert.Equal(2, result.Requests);
        Assert.Contains("fehlende Tag-Urteile", _mistral.ChatRequests[1].RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Budget_failure_returns_no_reply_and_cannot_create_tag_proposals()
    {
        await using var kenny = await HarnessAsync(0m);

        var result = await kenny.GetRequired<TagAnalyzer>().AnalyseAsync("job", Ocr, Proposal(), Ct);

        Assert.Equal(AnalysisProblem.DailyLimit, result.Problem);
        Assert.Null(result.ReplyJson);
        Assert.Empty(_mistral.ChatRequests);
    }

    [Fact]
    public async Task Retag_uses_stored_ocr_and_metadata_without_repeating_metadata()
    {
        await using var kenny = await HarnessAsync();
        var id = await kenny.SeedReviewAsync(new Kenny.Core.Jobs.ReviewDraft(), Ocr);
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiReply, MistralMock.ValidReply, Ct);
        _mistral.Chat(Ok(await RejectingReplyAsync(kenny)));

        var result = await kenny.Processor.RetagAsync(id, Ct);
        var proposal = await kenny.Processor.ProposalAsync(id, Ct);

        Assert.Null(result.Problem);
        Assert.Single(_mistral.ChatRequests);
        Assert.True(kenny.Folders.Exists(id, JobFolders.AiTagReply));
        Assert.Empty(proposal!.Review!.Proposed.Tags);
    }

    /// <summary>An export compares the job's row to know whether its files belong together.</summary>
    [Fact]
    public async Task Retag_shows_the_new_reply_only_together_with_the_changed_job()
    {
        await using var kenny = await HarnessAsync();
        var id = await kenny.SeedReviewAsync(new Kenny.Core.Jobs.ReviewDraft(), Ocr);
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiReply, MistralMock.ValidReply, Ct);
        _mistral.Chat(Ok(await RejectingReplyAsync(kenny)));
        await using var db = kenny.Database();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM jobs WHERE id = {id} FOR UPDATE", Ct);

        var retag = kenny.Processor.RetagAsync(id, Ct);
        await using var watcher = kenny.Database();
        while (!retag.IsCompleted && await watcher.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'
            """).SingleAsync(Ct) == 0)
            await Task.Delay(20, Ct);
        var early = kenny.Folders.Exists(id, JobFolders.AiTagReply);
        await transaction.CommitAsync(Ct);
        var result = await retag;

        Assert.False(early);
        Assert.NotNull(result.ReplyJson);
        Assert.Equal(result.ReplyJson, await kenny.Folders.ReadTextAsync(id, JobFolders.AiTagReply, Ct));
    }

    [Fact]
    public async Task Failed_retag_keeps_the_previous_reply_and_notes_why_on_the_job()
    {
        await using var kenny = await HarnessAsync(0m);
        var id = await kenny.SeedReviewAsync(new Kenny.Core.Jobs.ReviewDraft(), Ocr);
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiReply, MistralMock.ValidReply, Ct);
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiTagReply, """{"tags":[]}""", Ct);

        var result = await kenny.Processor.RetagAsync(id, Ct);
        var proposal = await kenny.Processor.ProposalAsync(id, Ct);

        Assert.Equal(AnalysisProblem.DailyLimit, result.Problem);
        Assert.True(kenny.Folders.Exists(id, JobFolders.AiTagReply));
        Assert.True(proposal!.TagsChecked);
        Assert.Equal(AnalysisProblem.DailyLimit, (await kenny.Store.GetAsync(id, Ct))!.TagProblem);
    }

    /// <summary>A complete answer that proposes no tag.</summary>
    static async Task<string> RejectingReplyAsync(JobHarness kenny)
    {
        var catalog = await kenny.GetRequired<TagStore>().CatalogAsync(Ct);
        return JsonSerializer.Serialize(new
        {
            tags = TaggingPrompt.Candidates(catalog).Select(candidate => new
            {
                name = candidate.Name,
                tag = candidate.IsYearly ? candidate.Name.Replace(TagDefinition.YearPlaceholder, "2026") : candidate.Name,
                urteil = "nein",
                grund = "No evidence.",
                beleg = "",
            }),
        });
    }

    async Task<JobHarness> HarnessAsync(decimal limit = 5m)
    {
        var kenny = new JobHarness(null, options =>
        {
            options.Mistral.Url = _mistral.Url;
            options.Mistral.DailyLimitUsd = limit;
            options.Context.File = JobHarness.ParityContext;
        });
        await kenny.PrepareAsync();
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        await kenny.GetRequired<TagStore>().ImportContextRulesAsync(Ct);
        return kenny;
    }

    static ModelReply Proposal() => new(
        "Synthetic invoice", "2026-03-01", "01.03.2026", "Musterfirma", "Musterfirma", "Rechnung", "Rechnung",
        [], [], "Synthetic invoice for Erika Muster.", "", "", []);

    public void Dispose() => _mistral.Dispose();
}
