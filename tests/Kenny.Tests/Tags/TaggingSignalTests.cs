using Kenny.Core.Ai;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Tags;

public sealed class TaggingSignalTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Text_matches_normalized_subject_terms_without_matching_a_longer_identifier()
    {
        var catalog = new TagCatalog(
        [
            new TagDefinition("Family")
            {
                Rule = "Documents concerning this family.",
                Subjects = [new TagSubject("Erika Muster", ["Kundennummer 4711"])],
            },
        ]);

        var exact = TagTextMatcher.Match(catalog, "ERIKA  MUSTER");
        var inside = TagTextMatcher.Match(catalog, "Kundennummer 47110");

        Assert.Equal("Erika Muster", Assert.Single(exact).Term);
        Assert.Empty(inside);
    }

    [Fact]
    public void Every_candidate_needs_one_verdict_and_yes_needs_a_verbatim_passage()
    {
        var candidates = new[]
        {
            new TagDefinition("Family") { Rule = "Documents concerning this family." },
            new TagDefinition("Tax") { Rule = "Documents useful for tax." },
        };
        const string valid = """
            {"tags":[
              {"name":"Family","tag":"Family","urteil":"ja","grund":"Directly concerned.","beleg":"Erika Muster"},
              {"name":"Tax","tag":"Tax","urteil":"nein","grund":"Not enough evidence.","beleg":""}
            ]}
            """;

        var parsed = TaggingReply.Parse(valid, candidates, "Erika Muster received a letter.");
        var missing = TaggingReply.Parse("""{"tags":[{"name":"Family","tag":"Family","urteil":"ja","grund":"Directly concerned.","beleg":"Erika Muster"}]}""", candidates, "Erika Muster");
        var invented = TaggingReply.Parse(valid.Replace("Erika Muster", "Erika Example"), candidates, "Erika Muster");
        var unknown = TaggingReply.Parse("""{"tags":[{"name":"Other","tag":"Other","urteil":"nein","grund":"No.","beleg":""}]}""", candidates, "Erika Muster");

        Assert.NotNull(parsed.Reply);
        Assert.Null(parsed.Error);
        Assert.Contains("fehlende", missing.Error, StringComparison.Ordinal);
        Assert.Contains("wörtlich", invented.Error, StringComparison.Ordinal);
        Assert.Contains("unbekannt", unknown.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_signals_prefill_unless_the_model_said_no_and_one_signal_or_suggest_mode_is_offered()
    {
        await using var kenny = new JobHarness(null, options => options.Context.File = JobHarness.ParityContext);
        await kenny.PrepareAsync();
        await kenny.GetRequired<Kenny.Core.Settings.ArchiveContextStore>().InitializeAsync(Ct);
        var user = await kenny.TestUserAsync();
        await using (var db = kenny.Database())
        {
            var job = new Kenny.Core.Jobs.Job
            {
                Id = "test-tag-signals",
                User = user.Username,
                Scanner = JobHarness.ScannerName,
                Preset = JobHarness.PageByPage,
                Created = DateTimeOffset.UtcNow.AddMinutes(1),
            };
            db.Jobs.Add(job);
            var correspondent = new Correspondent { Name = "Musterfirma" };
            var family = new DocumentTag { Name = "Family", Rule = "Documents concerning Erika Muster." };
            var household = new DocumentTag { Name = "Household", Rule = "Documents for this household." };
            var hidden = new DocumentTag { Name = "Hidden" };
            var unsure = new DocumentTag { Name = "Unsure", Rule = "Invoices." };
            var otherOwner = new Kenny.Core.Access.Account
            {
                Username = "other",
                NormalizedUsername = "OTHER",
                DisplayName = "Other",
                PasswordHash = "not-used",
                SecurityStamp = "synthetic-other",
                Created = TimeProvider.System.GetUtcNow(),
                Changed = TimeProvider.System.GetUtcNow(),
            };
            db.AddRange(correspondent, family, household, hidden, unsure, otherOwner);
            await db.SaveChangesAsync(Ct);
            var precedent = new Document
            {
                OwnerId = user.Id,
                Source = "test",
                SourceItemId = "precedent",
                SourcePart = 1,
                Title = "Synthetic earlier invoice",
                Correspondent = correspondent,
                FiledAt = DateTimeOffset.UtcNow,
            };
            precedent.Tags.Add(family);
            precedent.Tags.Add(household);
            precedent.Tags.Add(unsure);
            var privatePrecedent = new Document
            {
                OwnerId = otherOwner.Id,
                Source = "test",
                SourceItemId = "private-precedent",
                SourcePart = 1,
                Title = "Synthetic earlier invoice",
                Correspondent = correspondent,
                FiledAt = DateTimeOffset.UtcNow,
            };
            privatePrecedent.Tags.Add(hidden);
            db.Documents.AddRange(precedent, privatePrecedent);
            await db.SaveChangesAsync(Ct);
        }
        var catalog = new TagCatalog(
        [
            new TagDefinition("Family")
            {
                Rule = "Documents concerning this family.",
                Subjects = [new TagSubject("Erika Muster", [])],
            },
            new TagDefinition("Tax") { Rule = "Documents useful for tax.", Mode = TagMode.Suggest },
            new TagDefinition("Household")
            {
                Rule = "Documents for this household.",
                Subjects = [new TagSubject("Musterweg", [])],
            },
            new TagDefinition("Single")
            {
                Rule = "Invoices.",
                Subjects = [new TagSubject("Rechnung", [])],
            },
            new TagDefinition("Hidden") { Rule = "Documents used only by another owner." },
            new TagDefinition("Manual") { Mode = TagMode.Manual },
            new TagDefinition("Unsure") { Rule = "Invoices.", Subjects = [new TagSubject("Rechnung", [])] },
        ]);
        var proposal = new ModelReply(
            "Synthetic invoice", "2026-03-01", "01.03.2026", "Musterfirma", "Musterfirma", "Rechnung", "Rechnung",
            [], [], "Synthetic summary.", "", "", []);
        var reply = new TaggingReply(
        [
            new("Family", "Family", TaggingVerdictKind.Yes, "Erika is the recipient.", "Erika Muster"),
            new("Tax", "Tax", TaggingVerdictKind.Yes, "A tax document.", "Rechnung"),
            new("Household", "Household", TaggingVerdictKind.No, "Not for this household.", ""),
            new("Unsure", "Unsure", TaggingVerdictKind.Unsure, "Hard to say.", ""),
            new("Single", "Single", TaggingVerdictKind.Unsure, "Hard to say.", ""),
            new("Hidden", "Hidden", TaggingVerdictKind.No, "No evidence.", ""),
        ]);

        var decisions = await kenny.GetRequired<TagProposalService>().DecideAsync(
            "test-tag-signals", "Erika Muster, Rechnung, Musterweg", proposal, reply, catalog, Ct);
        var review = Reviewer.Review(proposal, "Erika Muster, Rechnung, Musterweg",
            kenny.GetRequired<ArchiveContextProvider>().Get()!, catalog, decisions);

        Assert.Equal([TagSignal.Model, TagSignal.Text, TagSignal.Precedent], decisions.Single(d => d.Name == "Family").Signals);
        Assert.Equal(["Family", "Unsure"], review.Proposed.Tags);
        var rejected = review.Checks.Single(check => check.Value == "Household");
        Assert.Equal((ValueGrade.HeldBack, ReviewReason.ModelDisagrees, TaggingVerdictKind.No), (rejected.Grade, rejected.Reason, rejected.Verdict));
        Assert.Equal(ReviewReason.SuggestOnly, review.Checks.Single(check => check.Value == "Tax").Reason);
        Assert.Equal(ReviewReason.OneTagSignal, review.Checks.Single(check => check.Value == "Single").Reason);
        Assert.Equal([TagSignal.Text, TagSignal.Precedent], decisions.Single(d => d.Name == "Household").Signals);
        Assert.Equal(ValueGrade.HeldBack, review.Checks.Single(check => check.Value == "Tax").Grade);
        Assert.DoesNotContain(decisions, decision => decision.Name == "Manual");
        Assert.DoesNotContain(decisions, decision => decision.Name == "Hidden");
    }
}
