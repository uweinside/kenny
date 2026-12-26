using Bunit;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.Tests.Data;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components.Pages;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class MaintenancePageTests
{
    [Fact]
    public async Task A_pending_suggestion_for_a_trashed_document_can_only_be_skipped()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var app = new KennyWebFactory(database.Settings.ToDictionary(pair => pair.Key, pair => (string?)pair.Value));
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var document = new Document
        {
            OwnerId = caller.Id,
            Source = "synthetic-web",
            SourceItemId = "maintenance-trashed",
            Title = "Synthetic document",
            TrashedAt = DateTimeOffset.UtcNow,
        };
        var session = new MaintenanceSession
        {
            OwnerId = caller.Id,
            State = MaintenanceSessionState.Active,
            VisibleDocumentCount = 1,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        };
        session.Items.Add(new MaintenanceSessionItem
        {
            SuggestionId = "synthetic-item",
            Kind = MaintenanceSuggestionKind.PoorOcr,
            Impact = MaintenanceImpact.Low,
            State = MaintenanceSessionItemState.Pending,
            Rank = 1,
            DocumentIds = [document.Id],
            EvidenceJson = "[]",
        });
        var factory = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            db.Accounts.Add(new Account
            {
                Id = caller.Id,
                Username = TestUser.Username,
                NormalizedUsername = "TESTER",
                DisplayName = "Test User",
                IsAdmin = true,
                SecurityStamp = "test",
            });
            db.Documents.Add(document);
            db.MaintenanceSessions.Add(session);
            await db.SaveChangesAsync(ct);
        }

        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        var sessions = app.Services.GetRequiredService<MaintenanceSessionService>();
        context.Services.AddSingleton(sessions);
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        var page = context.Render<MaintenancePage>(p => p.AddCascadingValue(authentication));
        const string unavailable = "One or more previewed documents are no longer available. No correction was applied.";
        page.WaitForAssertion(() => Assert.Single(page.FindAll("p, h2"), e => e.TextContent == unavailable));

        var decision = page.Find("section[aria-labelledby='decision']");
        var skip = Assert.Single(decision.QuerySelectorAll("button"));
        Assert.Equal("Skip", skip.TextContent.Trim());
        await skip.ClickAsync();

        Assert.Equal("Session complete", page.Find("#decision").TextContent.Trim());
        Assert.DoesNotContain(unavailable, page.Markup, StringComparison.Ordinal);
        var saved = Assert.IsType<MaintenanceSessionSnapshot>(await sessions.GetAsync(session.Id, caller, ct));
        Assert.Equal(MaintenanceSessionState.Completed, saved.State);
        Assert.Equal(MaintenanceSessionDecision.Skip, Assert.Single(saved.Items).Decision);
    }
}
