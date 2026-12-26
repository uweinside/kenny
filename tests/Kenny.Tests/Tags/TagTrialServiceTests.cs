using Kenny.Core.Ai;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Tags;

public sealed class TagTrialServiceTests : IDisposable
{
    readonly MistralMock _mistral = new();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Prepare_is_free_and_run_reports_gain_and_loss_without_changing_documents()
    {
        await using var kenny = await HarnessAsync();
        var caller = await kenny.TestUserAsync();
        var definition = new TagDefinition("Family trial")
        {
            Rule = "Documents that directly concern Erika Muster.",
            Subjects = [new TagSubject("Erika Muster", ["Kundennummer 4711"])],
        };
        await SeedAsync(kenny.Database(), caller.Id, positives: 1, negatives: 1);

        var prepared = await kenny.GetRequired<TagTrialService>().PrepareAsync(definition, caller, Ct);
        Assert.NotNull(prepared.Plan);
        var plan = prepared.Plan;

        Assert.Null(prepared.Problem);
        Assert.Equal((1, 1, 2), (plan.WithTag, plan.WithoutTag, plan.Count));
        Assert.True(plan.EstimatedCostUsd > 0);
        Assert.Empty(_mistral.ChatRequests);
        await using (var beforeRun = kenny.Database())
        {
            Assert.Empty(await beforeRun.AiTaskRuns.ToListAsync(Ct));
            Assert.Empty(await beforeRun.Costs.ToListAsync(Ct));
        }

        _mistral.Chat(
            (200, MistralMock.ChatAnswer(Verdict("Family trial", "nein", "The tag is wrong.", ""))),
            (200, MistralMock.ChatAnswer(Verdict("Family trial", "ja", "Erika is the recipient.", "Erika Muster"))));

        var result = await kenny.GetRequired<TagTrialService>().RunAsync(plan, definition, caller, Ct);

        Assert.Null(result.Problem);
        Assert.Equal((1, 1), (
            result.Items.Count(item => item.Outcome == TagTrialOutcome.WouldLose),
            result.Items.Count(item => item.Outcome == TagTrialOutcome.WouldGain)));
        Assert.Equal(2, _mistral.ChatRequests.Count);
        Assert.Equal(2, result.Requests);
        Assert.True(result.ActualCostUsd > 0);
        await using var db = kenny.Database();
        Assert.Equal(["Family trial"], (await db.Documents.Include(document => document.Tags)
            .Where(document => document.Title == "Positive synthetic document").SingleAsync(Ct)).Tags.Select(tag => tag.Name));
        Assert.Empty((await db.Documents.Include(document => document.Tags)
            .Where(document => document.Title == "Negative synthetic document").SingleAsync(Ct)).Tags);
        Assert.Equal(2, await db.AiTaskRuns.CountAsync(run => run.Name == "tag-rule-trial", Ct));
    }

    [Fact]
    public async Task A_stale_or_inaccessible_plan_cannot_run_and_the_sample_is_capped()
    {
        await using var kenny = await HarnessAsync();
        var caller = await kenny.TestUserAsync();
        var definition = new TagDefinition("Family trial") { Rule = "Documents concerning Erika Muster." };
        await SeedAsync(kenny.Database(), caller.Id, positives: 8, negatives: 8);
        var prepared = await kenny.GetRequired<TagTrialService>().PrepareAsync(definition, caller, Ct);
        Assert.NotNull(prepared.Plan);
        var plan = prepared.Plan;

        Assert.Equal(TagTrialService.SampleLimit, plan.Count);
        var stale = await kenny.GetRequired<TagTrialService>().RunAsync(
            plan, definition with { Rule = "Different rule." }, caller, Ct);
        Assert.Equal(TagTrialProblem.Changed, stale.Problem);
        Assert.Empty(_mistral.ChatRequests);

        await using (var db = kenny.Database())
        {
            var account = await db.Accounts.SingleAsync(account => account.Id == caller.Id, Ct);
            account.Disabled = true;
            await db.SaveChangesAsync(Ct);
        }
        var disabled = await kenny.GetRequired<TagTrialService>().RunAsync(plan, definition, caller, Ct);
        Assert.Equal(TagTrialProblem.NotAvailable, disabled.Problem);
        Assert.Empty(_mistral.ChatRequests);
    }

    [Fact]
    public async Task Daily_limit_and_cancellation_stop_before_another_paid_request()
    {
        await using var kenny = await HarnessAsync(0m);
        var caller = await kenny.TestUserAsync();
        var definition = new TagDefinition("Family trial") { Rule = "Documents concerning Erika Muster." };
        await SeedAsync(kenny.Database(), caller.Id, positives: 1, negatives: 1);
        var prepared = await kenny.GetRequired<TagTrialService>().PrepareAsync(definition, caller, Ct);
        Assert.NotNull(prepared.Plan);
        var plan = prepared.Plan;

        var result = await kenny.GetRequired<TagTrialService>().RunAsync(plan, definition, caller, Ct);

        Assert.Equal(TagTrialProblem.DailyLimit, result.Problem);
        Assert.Empty(result.Items);
        Assert.Empty(_mistral.ChatRequests);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            kenny.GetRequired<TagTrialService>().RunAsync(plan, definition, caller, cancelled.Token));
    }

    [Fact]
    public async Task Cancelling_an_in_flight_trial_keeps_the_conservative_spend_reservation()
    {
        await using var kenny = await HarnessAsync();
        var caller = await kenny.TestUserAsync();
        var definition = new TagDefinition("Family trial") { Rule = "Documents concerning Erika Muster." };
        await SeedAsync(kenny.Database(), caller.Id, positives: 1, negatives: 0);
        var prepared = await kenny.GetRequired<TagTrialService>().PrepareAsync(definition, caller, Ct);
        Assert.NotNull(prepared.Plan);
        _mistral.DelayedChat(TimeSpan.FromSeconds(2), Verdict("Family trial", "nein", "No evidence.", ""));
        using var cancel = new CancellationTokenSource();
        var run = kenny.GetRequired<TagTrialService>().RunAsync(prepared.Plan, definition, caller, cancel.Token);
        await WaitUntilAsync(async () =>
        {
            await using var db = kenny.Database();
            return await db.Costs.AnyAsync(Ct);
        });
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await using var db = kenny.Database();
        var task = await db.AiTaskRuns.SingleAsync(Ct);
        var cost = await db.Costs.SingleAsync(Ct);
        Assert.Equal(AiTaskState.Cancelled, task.State);
        Assert.True(cost.MicroUsd > 0);
        Assert.True(cost.Reserved);
    }

    async Task<JobHarness> HarnessAsync(decimal limit = 5m)
    {
        var harness = new JobHarness(null, options =>
        {
            options.Mistral.Url = _mistral.Url;
            options.Mistral.DailyLimitUsd = limit;
            options.Context.File = JobHarness.ParityContext;
        });
        await harness.PrepareAsync();
        await harness.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        return harness;
    }

    static async Task SeedAsync(KennyDb db, int ownerId, int positives, int negatives)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var disposed = db;
        var tag = new DocumentTag { Name = "Family trial", Rule = "Old rule" };
        db.Add(tag);
        await db.SaveChangesAsync(Ct);
        for (var i = 0; i < positives + negatives; i++)
        {
            var document = new Document
            {
                OwnerId = ownerId,
                Source = "test",
                SourceItemId = "trial-" + i,
                SourcePart = 1,
                Title = i < positives ? "Positive synthetic document" : "Negative synthetic document",
                Summary = "Synthetic invoice for Erika Muster.",
                FiledAt = DateTimeOffset.UtcNow,
                ReviewedAt = DateTimeOffset.UtcNow,
            };
            if (i < positives)
                document.Tags.Add(tag);
            var page = new DocumentPage { Number = 1, SourceNumber = 1 };
            page.Texts.Add(new DocumentPageText
            {
                Engine = PageTextEngine.Mistral,
                Text = "Erika Muster received invoice 4711 from Musterfirma.",
            });
            document.Pages.Add(page);
            db.Documents.Add(document);
        }
        await db.SaveChangesAsync(Ct);
    }

    static string Verdict(string tag, string verdict, string reason, string quote) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            tags = new[] { new { name = tag, tag = tag, urteil = verdict, grund = reason, beleg = quote } },
        });

    static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!await condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The provider request did not start.");
            await Task.Delay(20, Ct);
        }
    }

    public void Dispose() => _mistral.Dispose();
}
