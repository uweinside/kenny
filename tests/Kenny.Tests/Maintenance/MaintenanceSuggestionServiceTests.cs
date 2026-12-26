using Kenny.Core.Access;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Maintenance;

public sealed class MaintenanceSuggestionServiceTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Suggestions_are_ranked_deterministically_with_content_free_evidence_and_partial_documents()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = NewAccount("suggestion-owner");
        Guid missingDocumentId;
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(owner);
            await db.SaveChangesAsync(Ct);

            var firstCorrespondent = new Correspondent { Name = "Acme GmbH" };
            var secondCorrespondent = new Correspondent { Name = "ACME-GmbH" };
            var invoice = new DocumentType { Name = "Synthetic invoice" };
            var amount = new DocumentField { Name = "Synthetic amount", Kind = DocumentFieldKind.Money };
            var duplicateHash = new string('a', 64);
            var first = Document(owner.Id, "duplicate-1", "First duplicate",
                correspondent: firstCorrespondent, originalHash: duplicateHash);
            var second = Document(owner.Id, "duplicate-2", "Second duplicate",
                correspondent: secondCorrespondent, originalHash: duplicateHash);
            var withAmount = Document(owner.Id, "field-1", "Amount one", type: invoice);
            withAmount.Fields.Add(Value(amount, 12m));
            var withAnotherAmount = Document(owner.Id, "field-2", "Amount two", type: invoice);
            withAnotherAmount.Fields.Add(Value(amount, 34m));
            var withoutAmount = Document(owner.Id, "field-3", "Amount missing", type: invoice);
            var poorOcr = Document(owner.Id, "ocr-poor", "Poor OCR");
            poorOcr.Pages.Add(Page(PageTextEngine.Tesseract, "|||???---|||???"));
            var readableFallback = Document(owner.Id, "ocr-fallback", "Readable OCR fallback");
            var fallbackPage = new DocumentPage { Number = 1, SourceNumber = 1 };
            fallbackPage.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Tesseract, Text = "|||???---|||???" });
            fallbackPage.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Mistral, Text = "Synthetic readable invoice text" });
            readableFallback.Pages.Add(fallbackPage);

            db.Documents.AddRange(first, second, withAmount, withAnotherAmount, withoutAmount, poorOcr, readableFallback);
            await db.SaveChangesAsync(Ct);
            missingDocumentId = withoutAmount.Id;
        }

        var service = new MaintenanceSuggestionService(database);
        var firstReport = await service.GetAsync(Session(owner), Ct);
        var secondReport = await service.GetAsync(Session(owner), Ct);

        Assert.Equal(7, firstReport.VisibleDocumentCount);
        Assert.Equal([1, 2, 3, 4], firstReport.Suggestions.Select(s => s.Rank));
        Assert.Equal(
            [
                MaintenanceSuggestionKind.DuplicateOriginal,
                MaintenanceSuggestionKind.InconsistentCorrespondent,
                MaintenanceSuggestionKind.MissingTypedField,
                MaintenanceSuggestionKind.PoorOcr,
            ],
            firstReport.Suggestions.Select(s => s.Kind));
        Assert.Equal(
            firstReport.Suggestions.Select(s => (s.Id, s.Kind, s.Rank, s.ImpactScore, s.AffectedDocumentCount, s.DocumentIds)),
            secondReport.Suggestions.Select(s => (s.Id, s.Kind, s.Rank, s.ImpactScore, s.AffectedDocumentCount, s.DocumentIds)));

        var duplicate = firstReport.Suggestions[0];
        Assert.Equal(MaintenanceImpact.High, duplicate.Impact);
        Assert.Equal(2, duplicate.AffectedDocumentCount);
        Assert.Equal(new string('a', 64), Assert.IsType<DuplicateOriginalEvidence>(Assert.Single(duplicate.Evidence)).Sha256);

        var correspondent = firstReport.Suggestions[1];
        Assert.Equal(2, correspondent.AffectedDocumentCount);
        Assert.Equal(2, correspondent.Evidence.Count);
        Assert.All(correspondent.Evidence, evidence => Assert.IsType<CorrespondentVariantEvidence>(evidence));

        var missing = firstReport.Suggestions[2];
        Assert.Equal(missingDocumentId, Assert.Single(missing.DocumentIds));
        Assert.Equal(1, missing.AffectedDocumentCount);
        var missingEvidence = Assert.IsType<MissingFieldEvidence>(Assert.Single(missing.Evidence));
        Assert.Equal(MaintenanceFieldScope.DocumentType, missingEvidence.Scope);
        Assert.Equal(2, missingEvidence.PresentDocumentCount);
        Assert.Equal(3, missingEvidence.GroupDocumentCount);

        var poor = firstReport.Suggestions[3];
        Assert.Single(poor.DocumentIds);
        var poorEvidence = Assert.IsType<PoorOcrEvidence>(Assert.Single(poor.Evidence));
        Assert.Equal(0, poorEvidence.AlphanumericCharacters);
        Assert.Equal(15, poorEvidence.Characters);
        Assert.DoesNotContain(firstReport.Suggestions[3].Evidence, evidence =>
            evidence is PoorOcrEvidence e && e.Characters == 0);
    }

    [Fact]
    public async Task Access_policy_filters_every_suggestion_and_admins_get_no_bypass()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = NewAccount("document-owner");
        var other = NewAccount("other-reader");
        var admin = NewAccount("admin-reader", isAdmin: true);
        var hash = new string('b', 64);
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.AddRange(owner, other, admin);
            await db.SaveChangesAsync(Ct);
            db.Documents.AddRange(
                Document(owner.Id, "owner", "Owner original", originalHash: hash),
                Document(other.Id, "other", "Other original", originalHash: hash),
                Document(other.Id, "shared", "Shared original", householdVisible: true, originalHash: hash),
                Document(owner.Id, "partial", "Partial document"));
            await db.SaveChangesAsync(Ct);
        }

        var service = new MaintenanceSuggestionService(database);
        var ownerReport = await service.GetAsync(Session(owner), Ct);
        var otherReport = await service.GetAsync(Session(other), Ct);
        var adminReport = await service.GetAsync(Session(admin), Ct);

        Assert.Equal(3, ownerReport.VisibleDocumentCount);
        Assert.Equal(2, ownerReport.Suggestions.Single().AffectedDocumentCount);
        Assert.Equal(2, otherReport.VisibleDocumentCount);
        Assert.Equal(1, adminReport.VisibleDocumentCount);
        Assert.Empty(adminReport.Suggestions);
        Assert.Empty((await service.GetAsync(null, Ct)).Suggestions);
        Assert.Empty((await service.GetAsync(Session(owner) with { SecurityStamp = "stale" }, Ct)).Suggestions);

        await using (var db = database.CreateDbContext())
            await db.Accounts.Where(a => a.Id == other.Id)
                .ExecuteUpdateAsync(a => a.SetProperty(account => account.Disabled, true), Ct);
        Assert.Empty((await service.GetAsync(Session(other), Ct)).Suggestions);
    }

    [Fact]
    public async Task Each_shared_original_gets_its_own_stable_suggestion()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = NewAccount("multiple-original-owner");
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(owner);
            await db.SaveChangesAsync(Ct);
            var first = Document(owner.Id, "one", "First shared originals");
            var second = Document(owner.Id, "two", "Second shared originals");
            foreach (var document in new[] { first, second })
            {
                document.Assets.Add(new DocumentAsset
                {
                    Kind = DocumentAssetKind.Original,
                    Sha256 = new string('d', 64),
                    MediaType = "application/pdf",
                });
                document.Assets.Add(new DocumentAsset
                {
                    Kind = DocumentAssetKind.Original,
                    Sha256 = new string('e', 64),
                    MediaType = "application/pdf",
                });
            }
            db.Documents.AddRange(first, second);
            await db.SaveChangesAsync(Ct);
        }

        var report = await new MaintenanceSuggestionService(database).GetAsync(Session(owner), Ct);
        Assert.Equal(2, report.Suggestions.Count);
        Assert.Equal(2, report.Suggestions.Select(suggestion => suggestion.Id).Distinct().Count());
        Assert.Equal(
            [new string('d', 64), new string('e', 64)],
            report.Suggestions.Select(suggestion =>
                Assert.IsType<DuplicateOriginalEvidence>(Assert.Single(suggestion.Evidence)).Sha256).Order());
    }

    [Fact]
    public async Task Producing_suggestions_does_not_change_archive_records()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = NewAccount("read-only-owner");
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(owner);
            await db.SaveChangesAsync(Ct);
            db.Documents.AddRange(
                Document(owner.Id, "one", "Synthetic one", originalHash: new string('c', 64)),
                Document(owner.Id, "two", "Synthetic two", originalHash: new string('c', 64)));
            await db.SaveChangesAsync(Ct);
        }

        var service = new MaintenanceSuggestionService(database);
        Assert.NotEmpty((await service.GetAsync(Session(owner), Ct)).Suggestions);

        await using var verify = database.CreateDbContext();
        Assert.Equal(2, await verify.Documents.CountAsync(Ct));
        Assert.Equal(2, await verify.Set<DocumentAsset>().CountAsync(Ct));
        Assert.Equal(["Synthetic one", "Synthetic two"], await verify.Documents
            .OrderBy(document => document.SourceItemId).Select(document => document.Title).ToListAsync(Ct));
    }

    static Document Document(int ownerId, string item, string title,
        Correspondent? correspondent = null, DocumentType? type = null, string? originalHash = null,
        bool householdVisible = false)
    {
        var document = new Document
        {
            OwnerId = ownerId,
            HouseholdVisible = householdVisible,
            Source = "synthetic-maintenance",
            SourceItemId = item,
            Title = title,
            Correspondent = correspondent,
            Type = type,
        };
        if (originalHash is not null)
            document.Assets.Add(new DocumentAsset
            {
                Kind = DocumentAssetKind.Original,
                Sha256 = originalHash,
                MediaType = "application/pdf",
            });
        return document;
    }

    static DocumentFieldValue Value(DocumentField field, decimal amount) =>
        new()
        {
            Field = field,
            Kind = field.Kind,
            Number = amount,
            Currency = "EUR",
        };

    static DocumentPage Page(PageTextEngine engine, string text)
    {
        var page = new DocumentPage { Number = 1, SourceNumber = 1 };
        page.Texts.Add(new DocumentPageText { Engine = engine, Text = text });
        return page;
    }

    static Account NewAccount(string username, bool isAdmin = false) =>
        new()
        {
            Username = username,
            NormalizedUsername = username.ToUpperInvariant(),
            DisplayName = username,
            IsAdmin = isAdmin,
            SecurityStamp = "synthetic-" + username,
        };

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);
}
