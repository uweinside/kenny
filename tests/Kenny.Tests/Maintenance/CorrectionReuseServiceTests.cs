using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Maintenance;

public sealed class CorrectionReuseServiceTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Accepted_examples_and_explicit_rules_follow_the_document_access_policy()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("owner");
        var other = Account("other");
        var admin = Account("admin", true);
        Guid ownerCorrection;
        Guid sharedCorrection;
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.AddRange(owner, other, admin);
            await db.SaveChangesAsync(Ct);
            ownerCorrection = AddCorrection(db, owner.Id, "owner", "Musterfirma", false);
            AddCorrection(db, owner.Id, "irrelevant", "Anderefirma", false);
            AddCorrection(db, other.Id, "private", "Geheimfirma", false);
            sharedCorrection = AddCorrection(db, other.Id, "shared", "Musterfirma", true);
            await db.SaveChangesAsync(Ct);
        }

        var service = new CorrectionReuseService(database, FixedTime());
        Assert.Equal(CorrectionRuleResultStatus.Saved, (await service.SaveRuleAsync(
            new(CorrectionRuleTarget.Correspondent, null, "Musterfirma", "Musterfirma GmbH"), Session(owner), Ct)).Status);
        Assert.Equal(CorrectionRuleResultStatus.Saved, (await service.SaveRuleAsync(
            new(CorrectionRuleTarget.Correspondent, null, "Geheimfirma", "Private correction"), Session(other), Ct)).Status);
        Assert.Equal(CorrectionRuleResultStatus.Saved, (await service.SaveRuleAsync(
            new(CorrectionRuleTarget.Correspondent, null, "Musterfirma", "Shared spelling", HouseholdVisible: true),
            Session(other), Ct)).Status);

        var ownerSupport = await service.GetAsync(Session(owner), "Rechnung der Musterfirma", Ct);
        var otherSupport = await service.GetAsync(Session(other), "Rechnung der Musterfirma", Ct);
        var adminSupport = await service.GetAsync(Session(admin), "Rechnung der Musterfirma", Ct);

        Assert.Equal(new[] { ownerCorrection, sharedCorrection }.Order(),
            ownerSupport.Examples.Select(example => example.CorrectionId).Order());
        Assert.Equal(["Musterfirma GmbH", "Shared spelling"],
            ownerSupport.Rules.Select(rule => rule.Replacement).Order());
        Assert.Equal([sharedCorrection], otherSupport.Examples.Select(example => example.CorrectionId));
        Assert.Equal(["Shared spelling"], otherSupport.Rules.Select(rule => rule.Replacement));
        Assert.Equal([sharedCorrection], adminSupport.Examples.Select(example => example.CorrectionId));
        Assert.Equal(["Shared spelling"], adminSupport.Rules.Select(rule => rule.Replacement));
        Assert.Empty((await service.GetAsync(Session(owner) with { SecurityStamp = "stale" }, "Musterfirma", Ct)).Examples);
        Assert.Empty((await service.GetAsync(Session(owner), "Unbekannte OCR", Ct)).Examples);
        await using (var db = database.CreateDbContext())
            await db.Accounts.Where(a => a.Id == other.Id).ExecuteUpdateAsync(
                a => a.SetProperty(account => account.Disabled, true), Ct);
        Assert.Empty((await service.GetAsync(Session(other), "Musterfirma", Ct)).Rules);
    }

    [Fact]
    public async Task Jobs_reuse_only_the_stored_owners_current_visible_scope()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("job-owner");
        var other = Account("other-owner");
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.AddRange(owner, other);
            await db.SaveChangesAsync(Ct);
            AddCorrection(db, owner.Id, "owner", "Musterfirma", false);
            AddCorrection(db, other.Id, "private", "Musterfirma", false);
            db.Jobs.Add(new Kenny.Core.Jobs.Job
            {
                Id = "synthetic-job",
                User = owner.Username,
                Scanner = "Synthetic",
                Preset = "Synthetic",
                State = Kenny.Core.Jobs.JobState.Processing,
                Created = DateTimeOffset.UtcNow,
                Updated = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        var service = new CorrectionReuseService(database, FixedTime());
        var support = await service
            .GetForJobAsync("synthetic-job", "Musterfirma", Ct);

        Assert.Single(support.Examples);
        await using (var db = database.CreateDbContext())
            Assert.Equal(owner.Id, (await db.Documents
                .SingleAsync(d => d.Id == support.Examples[0].DocumentId, Ct)).OwnerId);
        Assert.Empty((await service.GetForJobAsync("missing", "Musterfirma", Ct)).Examples);
    }

    [Fact]
    public async Task Explicit_rules_are_structurally_validated_and_keep_their_original_owner()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("rule-owner");
        var admin = Account("admin", true);
        await using (var verify = database.CreateDbContext())
        {
            verify.Accounts.AddRange(owner, admin);
            await verify.SaveChangesAsync(Ct);
        }
        var service = new CorrectionReuseService(database, FixedTime());

        Assert.Equal(CorrectionRuleResultStatus.Invalid, (await service.SaveRuleAsync(
            new(CorrectionRuleTarget.CustomField, null, "from", "to"), Session(owner), Ct)).Status);
        Assert.Equal(CorrectionRuleResultStatus.Invalid, (await service.SaveRuleAsync(
            new(CorrectionRuleTarget.Title, "unexpected", "from", "to"), Session(owner), Ct)).Status);
        Assert.Equal(CorrectionRuleResultStatus.NotFound, (await service.SaveRuleAsync(
            new(CorrectionRuleTarget.Title, null, "from", "to"), Session(admin) with { SecurityStamp = "stale" }, Ct)).Status);
        var saved = await service.SaveRuleAsync(
            new(CorrectionRuleTarget.CustomField, "Reference", "before", "after"), Session(owner), Ct);
        Assert.Equal(CorrectionRuleResultStatus.Saved, saved.Status);

        await using var verifyDb = database.CreateDbContext();
        var rule = await verifyDb.CorrectionRules.SingleAsync(r => r.Id == saved.RuleId, Ct);
        Assert.Equal(owner.Id, rule.OwnerId);
        Assert.Equal("Reference", rule.TargetName);
    }

    static Guid AddCorrection(KennyDb db, int ownerId, string item, string correspondent, bool householdVisible)
    {
        var before = Snapshot("Original " + correspondent, "Corrigible " + correspondent);
        var after = before with { Title = "Corrected " + correspondent, Correspondent = correspondent };
        var correction = new DocumentCorrection
        {
            Revision = 2,
            ReviewedById = ownerId,
            ReviewedBy = "Synthetic reviewer",
            ReviewedAt = FixedTime().GetUtcNow(),
            BeforeJson = before.ToJson(),
            AfterJson = after.ToJson(),
        };
        db.Documents.Add(new Document
        {
            OwnerId = ownerId,
            HouseholdVisible = householdVisible,
            Source = "synthetic-corrections",
            SourceItemId = item,
            Revision = 2,
            Title = after.Title,
            Corrections = { correction },
        });
        return correction.Id;
    }

    static DocumentMetadataSnapshot Snapshot(string title, string correspondent) =>
        new(title, "", null, correspondent, "Synthetic type", [], []);

    static Account Account(string username, bool isAdmin = false) =>
        new()
        {
            Username = username,
            NormalizedUsername = username.ToUpperInvariant(),
            DisplayName = username,
            IsAdmin = isAdmin,
            SecurityStamp = "stamp-" + username,
        };

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);

    static FixedTime FixedTime() =>
        new FixedTime(new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero));
}
