using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Research;
using Kenny.Tests.Data;

namespace Kenny.Tests.Research;

public sealed class HybridResearchEvidenceRetrieverTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Selection_only_retrieves_visible_documents_that_match_current_filters()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = AddAccount(db, 1, "owner");
        var other = AddAccount(db, 2, "other");
        var visible = AddDocument(owner, "Visible receipt", "visible", "EUR 12.50", new(2026, 1, 1));
        var household = AddDocument(other, "Household receipt", "household", "EUR 7.25", new(2026, 1, 2));
        household.HouseholdVisible = true;
        var privateDocument = AddDocument(other, "Private receipt", "private", "EUR 99.00", new(2026, 1, 3));
        db.Documents.AddRange(visible, household, privateDocument);
        await db.SaveChangesAsync(Ct);
        var retriever = new HybridResearchEvidenceRetriever(new DocumentSearch(database), new DocumentReader(database));
        var workspace = new ResearchWorkspaceState
        {
            Filters = new DocumentSearchRequest
            {
                Text = "receipt",
                FromDate = new(2026, 1, 1),
                ThroughDate = new(2026, 1, 2),
                Limit = 25,
            },
            SelectedIds = [visible.Id, household.Id, privateDocument.Id],
        };

        var result = await retriever.RetrieveAsync(workspace, "What is the selected total?", Session(owner), Ct);

        Assert.False(result.TooLarge);
        Assert.Equal(new[] { visible.Id, household.Id }.Order(), result.Pages.Select(p => p.DocumentId).Order());
        Assert.All(result.Pages, page => Assert.Contains("EUR", page.Text, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Pages, page => page.DocumentId == privateDocument.Id);
    }

    static Account AddAccount(KennyDb db, int id, string name)
    {
        var account = new Account
        {
            Id = id,
            Username = name,
            NormalizedUsername = name.ToUpperInvariant(),
            DisplayName = name,
            SecurityStamp = "stamp-" + id,
        };
        db.Accounts.Add(account);
        return account;
    }

    static Document AddDocument(Account owner, string title, string item, string text, DateOnly date)
    {
        var document = new Document
        {
            OwnerId = owner.Id,
            Source = "synthetic",
            SourceItemId = item,
            Title = title,
            DocumentDate = date,
        };
        var page = new DocumentPage
        {
            Number = 1,
            SourceNumber = 1,
        };
        page.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Embedded, Text = text });
        document.Pages.Add(page);
        return document;
    }

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, false, account.SecurityStamp);
}
