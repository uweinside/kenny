using Kenny.Core.Jobs;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Tags;

/// <summary>What a tagging run that ends after the draft was made may do to it, and what it may teach a rule.</summary>
public sealed class TaggingRunTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static ValueCheck Tag(string name, ValueGrade grade) =>
        new(ReviewTarget.Tag(name), name, "", EvidenceGrade.Verbatim, ReviewTarget.Tag(name), grade, null);

    [Fact]
    public void A_later_run_fills_in_what_the_reviewer_did_not_remove()
    {
        var review = new ReviewResult(
            new ProposedValues(null, null, null, [], ["New", "Removed"]),
            [Tag("New", ValueGrade.Review), Tag("Removed", ValueGrade.Review), Tag("Maybe", ValueGrade.HeldBack)],
            [], ReviewStatus.NeedsReview, null, false);
        var draft = new ReviewDraft { Tags = ["Own"], OfferedTags = [], RejectedTags = ["Removed"] };
        var older = new ReviewDraft();

        Assert.True(draft.Offer(review));
        Assert.False(draft.Offer(review));
        Assert.False(older.Offer(review));

        Assert.Equal(["Own", "New"], draft.Tags);
        Assert.Equal(["New", "Removed", "Maybe"], draft.OfferedTags);
        Assert.Empty(older.Tags);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task The_track_record_counts_only_tags_the_reviewer_was_offered(bool offered, int rows)
    {
        await using var kenny = new JobHarness(null, o => o.Context.File = JobHarness.ParityContext);
        await kenny.PrepareAsync();
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        await kenny.GetRequired<TagStore>().SaveAsync(new TagDraft(null, null,
            new TagDefinition("Familie Muster") { Subjects = [new TagSubject("Erika Muster", [])] }), Ct);
        var id = await kenny.SeedReviewAsync(
            new ReviewDraft { Title = "Testrechnung", OfferedTags = offered ? ["Familie Muster"] : [] }, "Rechnung an Erika Muster");
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiReply, MistralMock.ValidReply, Ct);
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiTagReply,
            """{"tags":[{"name":"Familie Muster","tag":"Familie Muster","urteil":"ja","grund":"Empfängerin.","beleg":"Erika Muster"}]}""", Ct);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(id, "tester", 1, Ct));

        await using var db = kenny.Database();
        Assert.Equal(rows, await db.Documents.SelectMany(d => d.ReviewEvidence).CountAsync(e => e.Target == TargetKind.Tag, Ct));
    }
}
