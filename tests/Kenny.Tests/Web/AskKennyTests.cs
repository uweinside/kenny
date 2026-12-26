using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class AskKennyTests
{
    static readonly Dictionary<string, string?> Settings = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Research_and_Ask_pages_keep_the_same_filter_and_selection_scope()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        var documentId = await AddVisibleDocumentAsync(databases);
        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        await workspace.SaveAsync(new ResearchWorkspaceState
        {
            Filters = new DocumentSearchRequest { Text = "receipt", Limit = 25 },
            SelectedIds = [documentId],
        }, caller, Ct);
        using var client = app.CreateClient();

        var research = await client.GetStringAsync(new Uri("/research", UriKind.Relative), Ct);
        var ask = await client.GetStringAsync(new Uri("/research/ask", UriKind.Relative), Ct);

        Assert.Contains("Synthetic receipt", research, StringComparison.Ordinal);
        Assert.Contains("Ask Kenny", research, StringComparison.Ordinal);
        Assert.Contains("1 selected documents", ask, StringComparison.Ordinal);
        Assert.Contains("Follow-up questions keep this same scope", ask, StringComparison.Ordinal);
        Assert.Contains("Back to results", ask, StringComparison.Ordinal);
    }

    static async Task<Guid> AddVisibleDocumentAsync(IDbContextFactory<KennyDb> databases)
    {
        await using var db = await databases.CreateDbContextAsync(Ct);
        db.Accounts.Add(new Account
        {
            Id = 42,
            Username = TestUser.Username,
            NormalizedUsername = "TESTER",
            DisplayName = "Test User",
            IsAdmin = true,
            SecurityStamp = "test",
        });
        var document = new Document
        {
            OwnerId = 42,
            Source = "synthetic",
            SourceItemId = "research",
            Title = "Synthetic receipt",
        };
        var page = new DocumentPage { Number = 1, SourceNumber = 1 };
        page.Texts.Add(new() { Engine = PageTextEngine.Embedded, Text = "Synthetic receipt EUR 10.00" });
        document.Pages.Add(page);
        db.Documents.Add(document);
        await db.SaveChangesAsync(Ct);
        return document.Id;
    }
}
