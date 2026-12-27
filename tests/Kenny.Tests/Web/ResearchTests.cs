using System.Net;
using System.Reflection;
using System.Text.Json;
using Bunit;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Research;
using Kenny.FakeScanner;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components;
using Kenny.Web.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class ResearchTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly Dictionary<string, string?> Settings = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };
    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public void Research_page_streams_its_loading_state()
    {
        Assert.NotNull(typeof(ResearchPage).GetCustomAttribute<StreamRenderingAttribute>());
    }

    [Fact]
    public async Task Research_page_resumes_the_saved_selection_and_download_routes_are_private()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = TestUser.Username,
                NormalizedUsername = "TESTER",
                DisplayName = "Test User",
                IsAdmin = true,
                SecurityStamp = "test",
            });
            await db.SaveChangesAsync(Ct);
        }
        var blobs = app.Services.GetRequiredService<ArchiveBlobStore>();
        await using var bytes = new MemoryStream("Synthetic web research original"u8.ToArray());
        var sha256 = await blobs.StoreOriginalAsync(bytes, Ct);
        await using var preview = new MemoryStream(FakePages.Jpeg(1, 75, "RGB24"));
        var previewSha256 = await blobs.StoreDerivativeAsync(preview, Ct);
        var document = new Document
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000055"),
            OwnerId = 42,
            Source = "synthetic-web",
            SourceItemId = "research-page",
            Title = "Synthetic research page",
            Summary = "A resumable selection",
        };
        var page = new DocumentPage
        {
            Number = 1,
            SourceNumber = 1,
        };
        page.Texts.Add(new DocumentPageText
        {
            Engine = PageTextEngine.Embedded,
            Text = "Synthetic resumable text",
        });
        document.Pages.Add(page);
        document.Assets.Add(new DocumentAsset
        {
            Kind = DocumentAssetKind.Original,
            Sha256 = sha256,
            MediaType = "application/pdf",
        });
        var previewAsset = new DocumentAsset
        {
            Kind = DocumentAssetKind.Preview,
            Sha256 = previewSha256,
            MediaType = "image/jpeg",
        };
        document.Assets.Add(previewAsset);
        document.Tags.Add(new DocumentTag { Name = "Synthetic tag" });
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }

        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        await workspace.SaveAsync(new()
        {
            Filters = new DocumentSearchRequest { Text = "resumable" },
            SelectedIds = [document.Id],
            GroupBy = ResearchGroupBy.Type,
        }, caller, Ct);

        using var client = app.CreateClient();
        var html = await client.GetStringAsync(new Uri("/research", UriKind.Relative), Ct);
        Assert.Contains("Research", html, StringComparison.Ordinal);
        Assert.Contains("1 selected", html, StringComparison.Ordinal);
        Assert.Contains("Synthetic research page", html, StringComparison.Ordinal);
        Assert.Contains("Synthetic tag", html, StringComparison.Ordinal);
        Assert.Contains("Search documents", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Search and save", html, StringComparison.Ordinal);
        Assert.Contains("Export selection", html, StringComparison.Ordinal);
        Assert.Contains("Download originals", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"archive/{document.Id}?from=research\"", html, StringComparison.Ordinal);
        Assert.Contains($"archive/{document.Id}/assets/{previewAsset.Id}/thumbnail", html, StringComparison.Ordinal);
        // The prerendered result goes, encrypted, to the interactive page, which then does not search again.
        var handedOver = System.Text.RegularExpressions.Regex.Match(html, "<!--Blazor-Server-Component-State:([^-]+)-->");
        Assert.True(handedOver.Success);
        var state = app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Microsoft.AspNetCore.Components.Server.State")
            .Unprotect(Convert.FromBase64String(handedOver.Groups[1].Value));
        var entries = Assert.IsType<Dictionary<string, byte[]>>(JsonSerializer.Deserialize<Dictionary<string, byte[]>>(state));
        var serializer = new ResearchSnapshotSerializer();
        var snapshots = entries.Values.Select(value =>
        {
            try
            {
                return serializer.Restore(new System.Buffers.ReadOnlySequence<byte>(value));
            }
            catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or JsonException)
            {
                return null;
            }
        }).OfType<ResearchWorkspaceSnapshot>().ToArray();
        Assert.Equal("Synthetic research page", Assert.Single(Assert.Single(snapshots).Groups).Previews.Single().Title);

        using var export = await client.GetAsync(new Uri("/research/selection.json", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.True(export.Headers.CacheControl?.NoStore);
        Assert.Equal("kenny-research-selection.json", export.Content.Headers.ContentDisposition?.FileNameStar);
        var body = JsonSerializer.Deserialize<ResearchExport>(await export.Content.ReadAsByteArrayAsync(Ct), Json);
        Assert.Equal([document.Id], Assert.IsType<ResearchExport>(body).Documents.Select(d => d.Id));

        using var download = await client.GetAsync(new Uri("/research/selection.zip", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.True(download.Headers.CacheControl?.NoStore);
        Assert.Equal("application/zip", download.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Explorer_searches_typed_text_after_a_pause_and_saves_it_with_every_other_change()
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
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
                Source = "synthetic-web",
                SourceItemId = "explorer",
                Title = "Synthetic explorer document",
            };
            document.Tags.Add(new DocumentTag { Name = "Alpha" });
            document.Tags.Add(new DocumentTag { Name = "Beta" });
            document.Tags.Add(new DocumentTag { Name = "Gamma" });
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }
        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(workspace);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(new FixedTime(new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero)));
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var page = context.Render<ResearchPage>(p => p.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.Contains("Synthetic explorer document", page.Markup, StringComparison.Ordinal));

        // One letter waits for more; a pause searches without Enter.
        page.Find("#research-search").Input("S");
        page.Find("#research-search").Input("Synthetic explorer");
        page.WaitForAssertion(() => Assert.Contains("Synthetic explorer", page.Find("[aria-label='Active filters']").TextContent,
            StringComparison.Ordinal));
        var saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal("Synthetic explorer", saved.State.Filters.Text);
        Assert.Contains("Synthetic explorer document", page.Markup, StringComparison.Ordinal);

        // A change during the pause takes the typed text along, so neither is lost.
        page.Find("#research-search").Input("Synthetic");
        await page.Find("input[aria-label='Select Synthetic explorer document']").ChangeAsync(true);
        await page.Find("button[aria-pressed='false']").ClickAsync();
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal("Synthetic", saved.State.Filters.Text);
        Assert.Single(saved.State.SelectedIds);
        Assert.Equal(ResearchView.List, saved.State.View);
        Assert.Contains("Saved", page.Markup, StringComparison.Ordinal);
        Assert.Equal("Synthetic", page.Find("#research-search").GetAttribute("value"));
        Assert.Contains("+1", page.Markup, StringComparison.Ordinal);
        Assert.NotNull(page.Find("[data-research-clear]"));
        Assert.Equal("Clear search text", page.Find("[data-research-clear]").GetAttribute("aria-label"));
        Assert.NotNull(page.Find(".research-view-switcher"));
        Assert.Equal("Grid", page.Find("button[aria-label='Grid']").GetAttribute("title"));
        Assert.Equal("List", page.Find("button[aria-label='List']").GetAttribute("title"));
        var statusSlot = Assert.Single(page.FindAll("[role='status'].ml-auto"));
        Assert.Contains("w-40", statusSlot.ClassName, StringComparison.Ordinal);
        Assert.Contains("shrink-0", statusSlot.ClassName, StringComparison.Ordinal);

        await page.Find("[data-research-preview]").ClickAsync();
        Assert.Contains("No preview is available", page.Markup, StringComparison.Ordinal);
        await page.Find("[data-research-close]").ClickAsync();
        Assert.DoesNotContain(page.FindAll("select")[2].QuerySelectorAll("option"), option => option.GetAttribute("value") == "Correspondent");
        await page.FindAll("select")[2].ChangeAsync("Type");
        var group = page.Find("button[aria-expanded='true']");
        Assert.Contains("No document type (1)", group.TextContent, StringComparison.Ordinal);
        await group.ClickAsync();
        Assert.DoesNotContain("Synthetic explorer document", page.Markup, StringComparison.Ordinal);
        await page.Find("button[aria-expanded='false']").ClickAsync();

        await page.FindAll("button").Single(b => b.TextContent == "Custom range…").ClickAsync();
        Assert.Equal(2, page.FindAll("input[type=date]").Count);
        await page.FindAll("button").Single(b => b.TextContent == "Last month").ClickAsync();
        Assert.Empty(page.FindAll("input[type=date]"));
        var beta = page.FindAll("label").Single(l => l.TextContent.Trim() == "Beta").QuerySelector("input");
        Assert.NotNull(beta);
        await beta.ChangeAsync(true);
        Assert.Contains("Tags (1)", page.Markup, StringComparison.Ordinal);
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal("Synthetic", saved.State.Filters.Text);
        Assert.Equal(new DateOnly(2026, 2, 1), saved.State.Filters.FromDate);
        Assert.Single(saved.State.Filters.TagIds);

        // Enter searches at once, and clearing the text shows everything again without waiting.
        page.Find("#research-search").Input("another draft");
        await page.Find("form").SubmitAsync();
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal("another draft", saved.State.Filters.Text);
        Assert.Equal(new DateOnly(2026, 2, 1), saved.State.Filters.FromDate);
        Assert.Equal(new DateOnly(2026, 2, 28), saved.State.Filters.ThroughDate);
        Assert.Single(saved.State.Filters.TagIds);
        Assert.Single(saved.State.SelectedIds);
        await page.Find("button[aria-label='Clear search text']").ClickAsync();
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Null(saved.State.Filters.Text);
        await page.Find("button[aria-label='Remove Beta tag filter']").ClickAsync();
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Empty(saved.State.Filters.TagIds);
        Assert.Equal(new DateOnly(2026, 2, 1), saved.State.Filters.FromDate);
    }

    [Fact]
    public async Task Results_show_the_passage_as_text_link_to_the_page_and_say_when_they_are_only_close()
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        var document = new Document { OwnerId = 42, Source = "synthetic-web", SourceItemId = "passage", Title = "Synthetic policy" };
        for (var number = 1; number <= 3; number++)
        {
            var page = new DocumentPage { Number = number, SourceNumber = number };
            page.Texts.Add(new() { Engine = PageTextEngine.Embedded, Text = number == 1 ? "Contents" : $"<img src=x onerror=alert({number})> Gebäudeversicherung" });
            document.Pages.Add(page);
        }
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.Add(new Account { Id = 42, Username = TestUser.Username, NormalizedUsername = "TESTER", DisplayName = "Test User", IsAdmin = true, SecurityStamp = "test" });
            db.Documents.Add(document);
            for (var index = 0; index < 30; index++)
                db.Documents.Add(new Document { OwnerId = 42, Source = "synthetic-web", SourceItemId = $"many-{index}", Title = "Synthetic series" });
            await db.SaveChangesAsync(Ct);
        }
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(app.Services.GetRequiredService<ResearchWorkspaceService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(new FixedTime(new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero)));
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var research = context.Render<ResearchPage>(p => p.AddCascadingValue(authentication));
        research.WaitForElement("#research-search");
        async Task SearchAsync(string text)
        {
            research.Find("#research-search").Input(text);
            await research.Find("form").SubmitAsync();
        }

        await SearchAsync("Versicherung");
        Assert.Equal("<img src=x onerror=alert(2)> Gebäudeversicherung", research.Find(".research-passage").TextContent.Trim());
        Assert.Equal("versicherung", research.Find(".research-passage mark").TextContent);
        Assert.Empty(research.FindAll(".research-passage img"));
        Assert.Equal($"archive/{document.Id}?page={document.Pages[1].Id}&from=research", research.Find(".research-page a").GetAttribute("href"));
        Assert.Contains("2 matching pages", research.Markup, StringComparison.Ordinal);
        Assert.Contains("1 document<", research.Markup, StringComparison.Ordinal);
        Assert.Empty(research.FindAll("[data-close-matches]"));

        await SearchAsync("Versichrung");
        Assert.Contains("These come close", research.Find("[data-close-matches]").TextContent, StringComparison.Ordinal);

        await SearchAsync("series");
        Assert.Contains("1–25 of 30 documents", research.Markup, StringComparison.Ordinal);
        await research.FindAll("button").Single(b => b.TextContent == "Next").ClickAsync();
        Assert.Contains("26–30 of 30 documents", research.Markup, StringComparison.Ordinal);
        Assert.True(research.FindAll("button").Single(b => b.TextContent == "Next").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Delete_moves_only_own_documents_to_the_trash_and_the_trash_page_restores_them()
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        var own = new Document { OwnerId = 42, Source = "synthetic-web", SourceItemId = "own", Title = "Synthetic own document" };
        var shared = new Document
        {
            OwnerId = 43,
            Source = "synthetic-web",
            SourceItemId = "shared",
            Title = "Synthetic household document",
            HouseholdVisible = true,
        };
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.AddRange(
                new Account
                {
                    Id = 42,
                    Username = TestUser.Username,
                    NormalizedUsername = "TESTER",
                    DisplayName = "Test User",
                    IsAdmin = true,
                    SecurityStamp = "test",
                },
                new Account
                {
                    Id = 43,
                    Username = "other",
                    NormalizedUsername = "OTHER",
                    DisplayName = "Other",
                    SecurityStamp = "other",
                });
            db.Documents.AddRange(own, shared);
            await db.SaveChangesAsync(Ct);
        }
        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        await workspace.SaveAsync(new() { SelectedIds = [own.Id, shared.Id] }, caller, Ct);
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(workspace);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(new FixedTime(new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero)));
        context.Services.AddOptions<KennyOptions>();
        context.Services.AddSingleton<DateDisplay>();
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var page = context.Render<ResearchPage>(p => p.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.Contains("2 selected", page.Markup, StringComparison.Ordinal));

        await page.FindAll("button").Single(b => b.TextContent == "Delete…").ClickAsync();
        var dialog = page.Find("[data-delete-modal]");
        Assert.Contains("Selected documents: 2", dialog.TextContent, StringComparison.Ordinal);
        Assert.Contains("They go to the trash", dialog.TextContent, StringComparison.Ordinal);
        Assert.Contains("Only the owner can move a document to the trash", dialog.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("permanent", dialog.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.True(page.Find("[data-move-to-trash]").HasAttribute("disabled"));
        await page.Find("[data-delete-cancel]").ClickAsync();
        Assert.Empty(page.FindAll("[data-delete-modal]"));

        await page.Find("input[aria-label='Select Synthetic household document']").ChangeAsync(false);
        await page.FindAll("button").Single(b => b.TextContent == "Delete…").ClickAsync();
        Assert.Contains("Selected documents: 1", page.Find("[data-delete-modal]").TextContent, StringComparison.Ordinal);
        await page.Find("[data-move-to-trash]").ClickAsync();

        page.WaitForAssertion(() => Assert.Contains("The selected documents were moved to the trash.", page.Markup,
            StringComparison.Ordinal));
        Assert.Empty(page.FindAll("[data-delete-modal]"));
        Assert.DoesNotContain("Synthetic own document", page.Markup, StringComparison.Ordinal);
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            Assert.NotNull((await db.Documents.SingleAsync(d => d.Id == own.Id, Ct)).TrashedAt);
            Assert.Null((await db.Documents.SingleAsync(d => d.Id == shared.Id, Ct)).TrashedAt);
        }

        var trash = context.Render<TrashPage>(p => p.AddCascadingValue(authentication));
        trash.WaitForAssertion(() => Assert.Contains("Synthetic own document", trash.Markup, StringComparison.Ordinal));
        Assert.Contains("An administrator can remove the trash permanently", trash.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic household document", trash.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(trash.FindAll("button"), b => b.TextContent.Contains("permanent", StringComparison.OrdinalIgnoreCase));
        await trash.Find("input[aria-label='Select Synthetic own document']").ChangeAsync(true);
        await trash.FindAll("button").Single(b => b.TextContent == "Restore").ClickAsync();

        trash.WaitForAssertion(() => Assert.Contains("The trash is empty.", trash.Markup, StringComparison.Ordinal));
        Assert.Contains("The selected documents were restored.", trash.Find("p[role='status']").TextContent, StringComparison.Ordinal);
        await using var after = await databases.CreateDbContextAsync(Ct);
        Assert.Null((await after.Documents.SingleAsync(d => d.Id == own.Id, Ct)).TrashedAt);
    }

    [Fact]
    public async Task Visibility_changes_only_an_exact_all_owned_selection()
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        var own = new Document
        {
            OwnerId = 42,
            Source = "synthetic-web",
            SourceItemId = "visibility-own",
            Title = "Synthetic visibility owner",
        };
        var shared = new Document
        {
            OwnerId = 43,
            Source = "synthetic-web",
            SourceItemId = "visibility-shared",
            Title = "Synthetic visibility shared",
            HouseholdVisible = true,
        };
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.AddRange(
                new Account
                {
                    Id = 42,
                    Username = TestUser.Username,
                    NormalizedUsername = "TESTER",
                    DisplayName = "Test User",
                    IsAdmin = true,
                    SecurityStamp = "test",
                },
                new Account
                {
                    Id = 43,
                    Username = "other",
                    NormalizedUsername = "OTHER",
                    DisplayName = "Other",
                    SecurityStamp = "other",
                });
            db.Documents.AddRange(own, shared);
            await db.SaveChangesAsync(Ct);
        }
        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        await workspace.SaveAsync(new() { SelectedIds = [own.Id, shared.Id] }, caller, Ct);
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(workspace);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var page = context.Render<ResearchPage>(p => p.AddCascadingValue(
            Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)))));
        page.WaitForAssertion(() => Assert.Contains("2 selected", page.Markup, StringComparison.Ordinal));

        await page.FindAll("button").Single(button => button.TextContent == "Change visibility…").ClickAsync();
        var dialog = page.Find("[data-visibility-modal]");
        Assert.Contains("Only the owner can change document visibility", dialog.TextContent, StringComparison.Ordinal);
        Assert.All(dialog.QuerySelectorAll("button"), button =>
        {
            if (button.TextContent is "Private" or "Household visible")
                Assert.True(button.HasAttribute("disabled"));
        });
        await page.FindAll("button").Single(button => button.TextContent == "Cancel").ClickAsync();
        await page.Find("input[aria-label='Select Synthetic visibility shared']").ChangeAsync(false);
        await page.FindAll("button").Single(button => button.TextContent == "Change visibility…").ClickAsync();
        await page.FindAll("[data-visibility-modal] button")
            .Single(button => button.TextContent == "Household visible").ClickAsync();

        page.WaitForAssertion(() => Assert.Contains("Visibility changed for 1 selected documents.", page.Markup,
            StringComparison.Ordinal));
        await using var verify = await databases.CreateDbContextAsync(Ct);
        Assert.True((await verify.Documents.SingleAsync(d => d.Id == own.Id, Ct)).HouseholdVisible);
        Assert.True((await verify.Documents.SingleAsync(d => d.Id == shared.Id, Ct)).HouseholdVisible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refused_trash_action_shows_the_reason_and_refreshes_the_revision_for_a_retry(bool restore)
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        var document = new Document
        {
            OwnerId = caller.Id,
            Source = "synthetic-web",
            SourceItemId = "stale-revision",
            Title = "Synthetic document",
            TrashedAt = restore ? DateTimeOffset.UtcNow : null,
        };
        await using (var db = await databases.CreateDbContextAsync(Ct))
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
            await db.SaveChangesAsync(Ct);
        }

        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        if (!restore)
            await workspace.SaveAsync(new() { SelectedIds = [document.Id] }, caller, Ct);
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(workspace);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        context.Services.AddOptions<KennyOptions>();
        context.Services.AddSingleton<DateDisplay>();
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        IRenderedComponent<IComponent> page =
            restore ? context.Render<TrashPage>(p => p.AddCascadingValue(authentication))
                : context.Render<ResearchPage>(p => p.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.Contains("Synthetic document", page.Markup, StringComparison.Ordinal));
        if (restore)
            await page.Find("input[aria-label='Select Synthetic document']").ChangeAsync(true);
        else
            await page.FindAll("button").Single(b => b.TextContent == "Delete…").ClickAsync();

        await using var update = await databases.CreateDbContextAsync(Ct);
        await update.Documents.Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Revision, d => d.Revision + 1), Ct);
        await ConfirmAsync();

        Assert.Empty(page.FindAll("[data-delete-modal]"));
        Assert.Contains("The selection changed", page.Find("p[role='alert']").TextContent, StringComparison.Ordinal);
        Assert.Equal(restore, await update.Documents.AnyAsync(d => d.Id == document.Id && d.TrashedAt != null, Ct));

        if (!restore)
            await page.FindAll("button").Single(b => b.TextContent == "Delete…").ClickAsync();
        await ConfirmAsync();
        Assert.Equal(!restore, await update.Documents.AnyAsync(d => d.Id == document.Id && d.TrashedAt != null, Ct));
        Assert.Empty(page.FindAll("p[role='alert']"));

        Task ConfirmAsync() => restore
            ? page.FindAll("button").Single(b => b.TextContent == "Restore").ClickAsync()
            : page.Find("[data-move-to-trash]").ClickAsync();
    }

    [Fact]
    public async Task Changing_filters_immediately_updates_results_with_the_typed_text_and_keeps_the_selection()
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        var typeB = new DocumentType { Name = "Synthetic type B" };
        var sharedTag = new DocumentTag { Name = "Shared tag" };
        var first = new Document
        {
            OwnerId = 42,
            Source = "synthetic-web",
            SourceItemId = "filter-a",
            Title = "Synthetic result A",
            Correspondent = new Correspondent { Name = "Synthetic sender A" },
            Type = new DocumentType { Name = "Synthetic type A" },
            DocumentDate = new DateOnly(2026, 2, 15),
        };
        first.Tags.Add(new DocumentTag { Name = "Selected tag" });
        first.Tags.Add(sharedTag);
        var second = new Document
        {
            OwnerId = 42,
            Source = "synthetic-web",
            SourceItemId = "filter-b",
            Title = "Synthetic result B",
            Correspondent = new Correspondent { Name = "Synthetic sender B" },
            Type = typeB,
            DocumentDate = new DateOnly(2025, 1, 15),
        };
        second.Tags.Add(sharedTag);
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = TestUser.Username,
                NormalizedUsername = "TESTER",
                DisplayName = "Test User",
                IsAdmin = true,
                SecurityStamp = "test",
            });
            db.Documents.AddRange(first, second);
            await db.SaveChangesAsync(Ct);
        }

        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(workspace);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(new FixedTime(new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero)));
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var page = context.Render<ResearchPage>(p => p.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.Contains("Synthetic result A", page.Markup, StringComparison.Ordinal));
        await page.Find("input[aria-label='Select Synthetic result A']").ChangeAsync(true);
        page.Find("#research-search").Input("Synthetic result");

        await page.FindAll("button").Single(b => b.TextContent == "Synthetic sender A").ClickAsync();
        Assert.Contains("Synthetic result A", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic result B", page.Markup, StringComparison.Ordinal);
        var saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal("Synthetic result", saved.State.Filters.Text);
        Assert.NotNull(first.Correspondent);
        Assert.Equal(first.Correspondent.Id, saved.State.Filters.CorrespondentId);
        Assert.Equal([first.Id], saved.State.SelectedIds);

        await page.FindAll("button").Single(b => b.TextContent == "Any correspondent").ClickAsync();
        await page.FindAll("select")[0].ChangeAsync(typeB.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.DoesNotContain("Synthetic result A", page.Markup, StringComparison.Ordinal);
        Assert.Contains("Synthetic result B", page.Markup, StringComparison.Ordinal);
        await page.FindAll("select")[0].ChangeAsync("");

        var selectedTag = page.FindAll("label").Single(l => l.TextContent.Trim() == "Selected tag").QuerySelector("input");
        Assert.NotNull(selectedTag);
        await selectedTag.ChangeAsync(true);
        Assert.Contains("Synthetic result A", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic result B", page.Markup, StringComparison.Ordinal);
        var common = page.FindAll("label").Single(l => l.TextContent.Trim() == "Shared tag").QuerySelector("input");
        Assert.NotNull(common);
        await common.ChangeAsync(true);
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal(2, saved.State.Filters.TagIds.Count);
        var tagsMenu = page.FindAll("details").Single(d => d.QuerySelector("summary")?.TextContent.StartsWith("Tags", StringComparison.Ordinal) == true);
        var clearTags = tagsMenu.QuerySelector("button");
        Assert.NotNull(clearTags);
        await clearTags.ClickAsync();
        Assert.Contains("Synthetic result B", page.Markup, StringComparison.Ordinal);

        await page.FindAll("button").Single(b => b.TextContent == "Last month").ClickAsync();
        Assert.Contains("Synthetic result A", page.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic result B", page.Markup, StringComparison.Ordinal);
        await page.FindAll("button").Single(b => b.TextContent == "Custom range…").ClickAsync();
        await page.FindAll("input[type=date]")[0].ChangeAsync("2026-03-01");
        Assert.Contains("The start date must not be after the end date", page.Markup, StringComparison.Ordinal);
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal(new DateOnly(2026, 2, 1), saved.State.Filters.FromDate);
        await page.FindAll("input[type=date]")[1].ChangeAsync("2026-03-31");
        Assert.Contains("No matches found", page.Markup, StringComparison.Ordinal);
        Assert.Contains("img/kenny-review", page.Markup, StringComparison.Ordinal);
        saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal(new DateOnly(2026, 3, 1), saved.State.Filters.FromDate);
        Assert.Equal(new DateOnly(2026, 3, 31), saved.State.Filters.ThroughDate);
        Assert.Equal("Synthetic result", saved.State.Filters.Text);
        Assert.Equal([first.Id], saved.State.SelectedIds);
        Assert.Equal("Synthetic result", page.Find("#research-search").GetAttribute("value"));
    }

    [Fact]
    public async Task Selecting_on_a_later_page_keeps_the_page_while_unsent_drafts_do_not_change_the_results()
    {
        await using var app = new KennyWebFactory(Settings);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = TestUser.Username,
                NormalizedUsername = "TESTER",
                DisplayName = "Test User",
                IsAdmin = true,
                SecurityStamp = "test",
            });
            for (var index = 1; index <= 30; index++)
                db.Documents.Add(new Document
                {
                    OwnerId = 42,
                    Source = "synthetic-web",
                    SourceItemId = $"paged-{index}",
                    Title = $"Synthetic paged document {index}",
                    DocumentDate = new DateOnly(2026, 2, 1).AddDays(index - 1),
                });
            await db.SaveChangesAsync(Ct);
        }
        var workspace = app.Services.GetRequiredService<ResearchWorkspaceService>();
        await workspace.SaveAsync(new() { Filters = new DocumentSearchRequest { Text = "Synthetic", Sort = DocumentSearchSort.Newest } }, caller, Ct);
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(workspace);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentDeletionService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton<TimeProvider>(new FixedTime(new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero)));
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        context.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var page = context.Render<ResearchPage>(p => p.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.Contains("1–25 of 30 documents", page.Markup, StringComparison.Ordinal));
        await page.FindAll("button").Single(b => b.TextContent == "Next").ClickAsync();
        Assert.Contains("26–30 of 30 documents", page.Markup, StringComparison.Ordinal);

        // A new filter starts at the first page.
        await page.FindAll("button").Single(b => b.TextContent == "Custom range…").ClickAsync();
        await page.FindAll("input[type=date]")[0].ChangeAsync("2026-01-01");
        Assert.Contains("1–25 of 30 documents", page.Markup, StringComparison.Ordinal);
        await page.FindAll("button").Single(b => b.TextContent == "Next").ClickAsync();

        // A trailing space and an unfinished custom range change nothing that is searched.
        page.Find("#research-search").Input("Synthetic ");
        await page.FindAll("input[type=date]")[1].ChangeAsync("2025-12-01");
        await page.Find("input[aria-label='Select Synthetic paged document 1']").ChangeAsync(true);

        var saved = Assert.IsType<ResearchWorkspaceSnapshot>(await workspace.GetAsync(caller, Ct));
        Assert.Equal(25, saved.State.Filters.Offset);
        Assert.Single(saved.State.SelectedIds);
        Assert.Equal(new DateOnly(2026, 1, 1), saved.State.Filters.FromDate);
        Assert.Null(saved.State.Filters.ThroughDate);
        Assert.Contains("26–30 of 30 documents", page.Markup, StringComparison.Ordinal);
    }
}
