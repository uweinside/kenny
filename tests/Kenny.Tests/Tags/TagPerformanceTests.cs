using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;

namespace Kenny.Tests.Tags;

public sealed class TagPerformanceTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Visible_accepted_reviews_demote_a_poor_prefill_until_its_definition_changes()
    {
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var clock = new FixedTime(now);
        await using var kenny = new JobHarness(clock, null,
            options => options.Context.File = JobHarness.ParityContext);
        await kenny.PrepareAsync();
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        await kenny.GetRequired<TagStore>().ImportContextRulesAsync(Ct);
        var caller = await kenny.TestUserAsync();
        var store = kenny.GetRequired<TagStore>();
        var tag = Assert.Single(await store.ListAsync(Ct), record => record.Definition.Name == "Versicherung");
        var reviewedAt = now.AddMinutes(10);

        await SeedAsync(kenny, caller.Id, tag.Definition.Name, reviewedAt,
            prefillKept: 3, prefillRemoved: 7, suggestKept: 1, suggestRemoved: 1, handAdded: 1);
        await SeedInvisibleAsync(kenny, reviewedAt, tag.Definition.Name, prefillRemoved: 1);
        await AddJobAsync(kenny, "tag-performance-current", caller.Username, now.AddHours(1));

        var track = Assert.Single(await store.TracksAsync(caller, Ct), record => record.TagId == tag.Id);
        var catalog = await store.CatalogForJobAsync("tag-performance-current", Ct);
        await using (var db = kenny.Database())
            Assert.Equal(TagMode.Prefill, db.Set<DocumentTag>().Single(stored => stored.Id == tag.Id).Mode);

        Assert.Equal((3, 7, 1, 1, 1),
            (track.PrefillKept, track.PrefillRemoved, track.SuggestKept, track.SuggestRemoved, track.AddedByHand));
        Assert.Equal(0.7m, track.PrefillRemovalRate);
        Assert.True(track.Demoted);
        Assert.Equal(TagMode.Suggest, track.EffectiveMode);
        Assert.Equal(TagMode.Suggest, catalog.Find("Versicherung")?.Mode);
        Assert.Equal(9, track.Disagreements.Count);

        clock.Now = now.AddHours(2);
        var saved = await store.SaveAsync(new TagDraft(tag.Id, tag.Snapshot, tag.Definition with
        {
            Rule = "Policen und Beitragsrechnungen; Werbung ausschließen.",
        }), Ct);

        Assert.True(saved.Saved);
        var reset = Assert.Single(await store.TracksAsync(caller, Ct), record => record.TagId == tag.Id);
        Assert.Equal((0, 0), (reset.PrefillKept, reset.PrefillRemoved));
        Assert.False(reset.Demoted);
        Assert.Equal(TagMode.Prefill, (await store.CatalogForJobAsync("tag-performance-current", Ct)).Find("Versicherung")?.Mode);
    }

    static async Task SeedAsync(
        JobHarness kenny,
        int ownerId,
        string tagName,
        DateTimeOffset reviewedAt,
        int prefillKept,
        int prefillRemoved,
        int suggestKept,
        int suggestRemoved,
        int handAdded)
    {
        await using var db = kenny.Database();
        var tag = db.Set<DocumentTag>().Single(stored => stored.Name == tagName);
        var index = 0;
        async Task Add(ValueGrade? grade, bool present, string kind)
        {
            var id = $"track-{kind}-{index++}";
            var job = new Job
            {
                Id = id,
                User = "tester",
                Scanner = JobHarness.ScannerName,
                Preset = JobHarness.PageByPage,
                State = JobState.Done,
                Created = reviewedAt.AddMinutes(-index),
                Updated = reviewedAt,
            };
            db.Jobs.Add(job);
            var document = new Document
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                Source = "scan",
                SourceItemId = id,
                SourcePart = 1,
                Title = $"Synthetic {kind} {index}",
                FiledAt = reviewedAt,
                ReviewedAt = reviewedAt,
            };
            if (present)
                document.Tags.Add(tag);
            document.Jobs.Add(new DocumentJob { JobId = id });
            if (grade is { } value)
            {
                document.ReviewEvidence.Add(new DocumentReviewEvidence
                {
                    Target = TargetKind.Tag,
                    TargetName = tagName,
                    Value = tagName,
                    Quote = "Synthetic quotation",
                    EvidenceGrade = EvidenceGrade.Verbatim,
                    Grade = value,
                });
            }
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }

        for (var i = 0; i < prefillKept; i++)
            await Add(ValueGrade.Review, true, "prefill-kept");
        for (var i = 0; i < prefillRemoved; i++)
            await Add(ValueGrade.Review, false, "prefill-removed");
        for (var i = 0; i < suggestKept; i++)
            await Add(ValueGrade.HeldBack, true, "suggest-kept");
        for (var i = 0; i < suggestRemoved; i++)
            await Add(ValueGrade.HeldBack, false, "suggest-removed");
        for (var i = 0; i < handAdded; i++)
            await Add(null, true, "hand-added");
    }

    static async Task SeedInvisibleAsync(JobHarness kenny, DateTimeOffset reviewedAt, string tagName, int prefillRemoved)
    {
        await using var db = kenny.Database();
        var account = new Kenny.Core.Access.Account
        {
            Username = "private",
            NormalizedUsername = "PRIVATE",
            DisplayName = "Private",
            PasswordHash = "not-used",
            SecurityStamp = "private-stamp",
            Created = reviewedAt.AddMinutes(-1),
            Changed = reviewedAt.AddMinutes(-1),
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        var tag = db.Set<DocumentTag>().Single(stored => stored.Name == tagName);
        for (var i = 0; i < prefillRemoved; i++)
        {
            var id = $"private-{i}";
            db.Jobs.Add(new Job
            {
                Id = id,
                User = account.Username,
                Scanner = JobHarness.ScannerName,
                Preset = JobHarness.PageByPage,
                State = JobState.Done,
                Created = reviewedAt.AddMinutes(-1),
                Updated = reviewedAt,
            });
            var document = new Document
            {
                Id = Guid.NewGuid(),
                OwnerId = account.Id,
                Source = "scan",
                SourceItemId = id,
                SourcePart = 1,
                Title = "Private synthetic review",
                FiledAt = reviewedAt,
                ReviewedAt = reviewedAt,
            };
            document.Jobs.Add(new DocumentJob { JobId = id });
            document.Tags.Add(tag);
            document.ReviewEvidence.Add(new DocumentReviewEvidence
            {
                Target = TargetKind.Tag,
                TargetName = tagName,
                Value = tagName,
                Quote = "Synthetic quotation",
                EvidenceGrade = EvidenceGrade.Verbatim,
                Grade = ValueGrade.Review,
            });
            db.Documents.Add(document);
        }
        await db.SaveChangesAsync(Ct);
    }

    static async Task AddJobAsync(JobHarness kenny, string id, string username, DateTimeOffset created)
    {
        await using var db = kenny.Database();
        db.Jobs.Add(new Job
        {
            Id = id,
            User = username,
            Scanner = JobHarness.ScannerName,
            Preset = JobHarness.PageByPage,
            Created = created,
            Updated = created,
        });
        await db.SaveChangesAsync(Ct);
    }
}
