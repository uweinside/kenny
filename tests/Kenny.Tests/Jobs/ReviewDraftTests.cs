using Kenny.Core.Ai;
using Kenny.Core.Jobs;
using Kenny.Core.Rules;

namespace Kenny.Tests.Jobs;

public sealed class ReviewDraftTests
{
    static readonly ArchiveContext Context = ArchiveContext.Load(JobHarness.ParityContext);

    static Proposal Proposal(string title = "Rechnung Bürostuhl – Musterfirma") =>
        new(ModelReply.Parse($$"""{"titel":"{{title}}","korrespondent":"Musterfirma GmbH","kurz":" Rechnung über einen Bürostuhl. ","tags":[],"felder":[]}"""),
            new ReviewResult(
                new ProposedValues("2024-03-01", "Musterfirma GmbH", "Rechnung", [new("Rechnungsbetrag", "123,45 EUR")], ["Versicherung"]),
                [], [], ReviewStatus.Proposal, null, false));

    static ReviewDraft Valid() => new()
    {
        Title = "Rechnung Bürostuhl",
        Date = "2024-03-01",
        Correspondent = "Musterfirma GmbH",
        Fields = { new DraftField { Name = "Rechnungsbetrag", Value = "123,45 EUR" } },
    };

    [Fact]
    public void Draft_takes_the_accepted_values_and_drops_the_correspondent_from_the_title()
    {
        var draft = ReviewDrafts.Create(Proposal(), Context);

        Assert.Equal("Rechnung Bürostuhl", draft.Title);
        Assert.Equal("2024-03-01", draft.Date);
        Assert.Equal("Musterfirma GmbH", draft.Correspondent);
        Assert.Equal("Rechnung", draft.DocumentType);
        Assert.Equal(["Versicherung"], draft.Tags);
        Assert.Equal("Rechnung über einen Bürostuhl.", draft.Summary);
        Assert.Equal("123,45 EUR", draft.Fields.Single(f => f.Name == "Rechnungsbetrag").Value);
    }

    [Fact]
    public void Draft_lists_every_custom_field_of_the_context()
    {
        var draft = ReviewDrafts.Create(Proposal(), Context);

        Assert.Equal(Context.CustomFields.Select(f => f.Name), draft.Fields.Select(f => f.Name));
        Assert.Contains(draft.Fields, f => f.Name == "Zahlungsbetrag" && f.Value.Length == 0);
    }

    [Fact]
    public void Draft_without_a_proposal_is_empty_for_filing_by_hand()
    {
        var draft = ReviewDrafts.Create(null, Context);

        Assert.Equal("", draft.Title);
        Assert.Empty(draft.Tags);
        Assert.All(draft.Fields, f => Assert.Equal("", f.Value));
    }

    [Fact]
    public void Valid_draft_has_no_problems() =>
        Assert.Empty(ReviewDrafts.Validate(Valid(), Context));

    [Fact]
    public void Empty_and_overlong_titles_are_problems()
    {
        var draft = Valid();
        draft.Title = " ";
        Assert.Contains(ReviewDrafts.Validate(draft, Context), p => p.Kind == DraftProblemKind.TitleMissing);
        draft.Title = new string('x', 129);
        Assert.Contains(ReviewDrafts.Validate(draft, Context), p => p.Kind == DraftProblemKind.TitleTooLong);
    }

    [Theory]
    [InlineData("2024-02-30")]
    [InlineData("01.03.2024")]
    public void Invalid_date_is_a_problem(string date)
    {
        var draft = Valid();
        draft.Date = date;

        Assert.Contains(ReviewDrafts.Validate(draft, Context), p => p.Kind == DraftProblemKind.DateInvalid);
    }

    [Fact]
    public void Amount_without_a_currency_is_a_field_problem()
    {
        var draft = Valid();
        draft.Fields[0].Value = "123,45";

        var problem = Assert.Single(ReviewDrafts.Validate(draft, Context));

        Assert.Equal(new DraftProblem(DraftProblemKind.FieldInvalid, "Rechnungsbetrag", FieldValueProblem.AmountOrCurrencyUnclear), problem);
    }

    [Fact]
    public void Fields_are_checked_against_the_context_without_paperless()
    {
        // A field the context does not list is text, so any value fits; Paperless is not asked (decision 24).
        var draft = Valid();
        draft.Fields.Add(new DraftField { Name = "Unbekannt", Value = "x" });

        Assert.Empty(ReviewDrafts.Validate(draft, Context));
    }

    [Fact]
    public async Task Draft_is_created_once_and_then_read_back()
    {
        await using var harness = new JobHarness();
        await harness.PrepareAsync();
        var id = await harness.SeedReviewAsync(Valid());
        harness.Folders.Remove(id, JobFolders.ReviewDraft);

        var created = await harness.Drafts.GetOrCreateAsync(id, TestContext.Current.CancellationToken);
        created.Title = "Geändert";
        await harness.Drafts.SaveAsync(id, created, TestContext.Current.CancellationToken);

        Assert.Equal("Geändert", (await harness.Drafts.GetOrCreateAsync(id, TestContext.Current.CancellationToken)).Title);
    }

    [Fact]
    public async Task Save_from_a_stale_browser_does_not_overwrite_the_newer_draft()
    {
        await using var harness = new JobHarness();
        await harness.PrepareAsync();
        var id = await harness.SeedReviewAsync(Valid());
        var first = await harness.Drafts.GetAsync(id, TestContext.Current.CancellationToken);
        var second = await harness.Drafts.GetAsync(id, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.NotNull(second);

        first.Title = "Neuere Fassung";
        var saved = await harness.Drafts.SaveAsync(id, first, TestContext.Current.CancellationToken);
        second.Title = "Veraltete Fassung";
        var stale = await harness.Drafts.SaveAsync(id, second, TestContext.Current.CancellationToken);

        Assert.Equal(DraftSaveStatus.Saved, saved.Status);
        Assert.Equal(DraftSaveStatus.Conflict, stale.Status);
        var current = await harness.Drafts.GetAsync(id, TestContext.Current.CancellationToken);
        Assert.Equal("Neuere Fassung", current?.Title);
        Assert.Equal(first.Revision, current?.Revision);
    }

    [Fact]
    public async Task Failed_save_keeps_the_draft_revision_and_reports_failure()
    {
        await using var harness = new JobHarness();
        await harness.PrepareAsync();
        var id = await harness.SeedReviewAsync(Valid());
        var draft = await harness.Drafts.GetAsync(id, TestContext.Current.CancellationToken);
        Assert.NotNull(draft);
        harness.Folders.Remove(id, JobFolders.ReviewDraft);
        Directory.CreateDirectory(harness.Folders.File(id, JobFolders.ReviewDraft));
        draft.Revision = 0;
        draft.Title = "Unsaved";

        var result = await harness.Drafts.SaveAsync(id, draft, TestContext.Current.CancellationToken);

        Assert.Equal(DraftSaveStatus.Failed, result.Status);
        Assert.Equal(0, draft.Revision);
        Assert.Equal("Unsaved", draft.Title);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(harness.Folders.File(id, JobFolders.ReviewDraft)) ?? "", ".tmp-*"));
    }
}
