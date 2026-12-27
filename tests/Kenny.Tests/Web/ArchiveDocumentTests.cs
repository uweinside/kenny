using System.Net;
using Bunit;
using ImageMagick;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.FakeScanner;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components.Pages;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class ArchiveDocumentTests
{
    static readonly Dictionary<string, string?> Settings = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };
    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;
    static ReadOnlySpan<byte> Bytes => "Synthetic archive bytes"u8;

    [Fact]
    public async Task Archive_page_and_asset_are_opened_by_document_access_without_job_folders()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await AddTestAccountsAsync(databases);
        var blobs = app.Services.GetRequiredService<ArchiveBlobStore>();
        var writer = app.Services.GetRequiredService<DocumentWriter>();
        using var original = new MemoryStream(Bytes.ToArray());
        using var preview = new MemoryStream(Bytes.ToArray());
        var id = await writer.FileAsync(new DocumentFiling(
            new("synthetic-import", "outside-jobs", 1), 42, "Synthetic archived title",
            [new(1, 9, [new(PageTextEngine.Tesseract, "Synthetic archived title")])],
            [
                new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)]),
                new(DocumentAssetKind.Preview, "image/jpeg", preview, [new(1, 1)]),
            ]), Ct);

        using var client = app.CreateClient();
        var html = await client.GetStringAsync(new Uri($"/archive/{id}", UriKind.Relative), Ct);
        Assert.Contains("Document details", html, StringComparison.Ordinal);
        Assert.Contains("Source page 9", html, StringComparison.Ordinal);
        Assert.Contains($"archive/{id}/assets/", html, StringComparison.Ordinal);
        Assert.Contains("Save changes", html, StringComparison.Ordinal);
        Assert.Contains("File info", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Discard job", html, StringComparison.Ordinal);

        var researchHtml = await client.GetStringAsync(new Uri($"/archive/{id}?from=research", UriKind.Relative), Ct);
        Assert.Contains("href=\"research\"", researchHtml, StringComparison.Ordinal);
        Assert.Contains("Back to results", researchHtml, StringComparison.Ordinal);

        var read = Assert.IsType<DocumentDetails>(await new DocumentReader(databases).GetAsync(id,
            new SignedInUser(42, TestUser.Username, "Test User", true, "test"), Ct));
        var asset = read.Assets.Single(a => a.Kind == DocumentAssetKind.Original);
        using var response = await client.GetAsync(new Uri($"/archive/{id}/assets/{asset.Id}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(Bytes.ToArray(), await response.Content.ReadAsByteArrayAsync(Ct));
        using var direct = await blobs.OpenOriginalAsync(asset.Sha256, Ct);
    }

    /// <summary>An imported or restored original can be a web page. It must not run as a part of Kenny.</summary>
    [Theory]
    [InlineData("Application/PDF", false)]
    [InlineData("text/plain; charset=utf-8", false)]
    [InlineData("text/html", true)]
    [InlineData("image/svg+xml", true)]
    [InlineData("application/xhtml+xml; charset=utf-8", true)]
    public async Task An_original_that_could_run_scripts_is_only_downloaded(string mediaType, bool downloaded)
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await AddTestAccountsAsync(databases);
        using var original = new MemoryStream(Bytes.ToArray());
        var id = await app.Services.GetRequiredService<DocumentWriter>().FileAsync(new DocumentFiling(
            new("synthetic-import", "active", 1), 42, "Synthetic title", [], [new(DocumentAssetKind.Original, mediaType, original, [])]), Ct);

        using var client = app.CreateClient();
        using var response = await client.GetAsync(new Uri($"/archive/{id}/assets/{await GetAssetIdAsync(databases, id)}", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(downloaded, response.Content.Headers.ContentDisposition?.DispositionType == "attachment");
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task Archive_editor_tracks_reverted_changes_discards_and_saves_pending_tags()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await AddTestAccountsAsync(databases);
        var editor = app.Services.GetRequiredService<DocumentEditor>();
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        using var original = new MemoryStream(Bytes.ToArray());
        var id = await app.Services.GetRequiredService<DocumentWriter>().FileAsync(new DocumentFiling(
            new("synthetic-import", "editor", 1), 42, "Synthetic title",
            [new(1, 1, [])], [new(DocumentAssetKind.Original, "application/pdf", original, [])]), Ct);

        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(editor);
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DateDisplay>());
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        var page = context.Render<ArchiveDocumentPage>(p => p.Add(c => c.Id, id).AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#title")));
        var save = () => page.FindAll("button").Single(b => b.TextContent.Trim() == "Save changes");
        var discard = () => page.FindAll("button").Single(b => b.TextContent.Trim() == "Discard");

        Assert.True(save().HasAttribute("disabled"));
        await page.FindAll("button").Single(b => b.TextContent.Trim() == "+ Add field").ClickAsync();
        await page.FindAll("button").Single(b => b.TextContent.Trim() == "Document type").ClickAsync();
        Assert.NotEmpty(page.FindAll("#type"));
        Assert.True(save().HasAttribute("disabled"));
        await page.Find("#title").InputAsync("Changed");
        Assert.False(save().HasAttribute("disabled"));
        await page.Find("#title").InputAsync("Synthetic title");
        Assert.True(save().HasAttribute("disabled"));

        await page.Find("#tag").InputAsync("Pending");
        Assert.False(save().HasAttribute("disabled"));
        await discard().ClickAsync();
        Assert.True(save().HasAttribute("disabled"));
        Assert.Empty(page.FindAll("button[aria-label='Remove Pending']"));

        await page.Find("#title").InputAsync("Changed");
        await page.Find("#tag").InputAsync("Pending");
        await page.InvokeAsync(() => page.Instance.SaveShortcutAsync());
        var saved = Assert.IsType<DocumentEditorSnapshot>(await editor.GetAsync(id, caller, Ct));
        Assert.Equal("Changed", saved.Document.Title);
        Assert.Contains(saved.Document.Tags, t => t.Name == "Pending");
        Assert.Single(saved.Document.Corrections);
        Assert.True(save().HasAttribute("disabled"));

        await page.Find("#title").InputAsync("Browser edit");
        var otherDraft = DocumentEditor.Draft(saved.Document);
        otherDraft.Metadata.Title = "Other browser";
        Assert.Equal(DocumentCorrectionStatus.Saved, (await editor.CorrectAsync(id, otherDraft, caller, Ct)).Status);
        await page.InvokeAsync(() => page.Instance.SaveShortcutAsync());
        Assert.Contains("changed in another browser", page.Markup, StringComparison.Ordinal);
        Assert.Equal("Browser edit", page.Find("#title").GetAttribute("value"));
        Assert.Single(page.FindAll("button"), b => b.TextContent.Trim() == "Reload latest version");
    }

    [Fact]
    public async Task Only_the_owner_sees_and_can_use_the_document_visibility_control()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await AddTestAccountsAsync(databases);
        var owner = new SignedInUser(43, "other", "Other User", false, "other");
        var admin = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Documents.Add(new Document
            {
                OwnerId = owner.Id,
                HouseholdVisible = true,
                Source = "synthetic-import",
                SourceItemId = "owner-visibility",
                Title = "Synthetic shared document",
            });
            await db.SaveChangesAsync(Ct);
        }
        await using var before = await databases.CreateDbContextAsync(Ct);
        var document = await before.Documents.SingleAsync(Ct);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentEditor>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentVisibilityService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DateDisplay>());
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(admin)));
        var nonOwnerPage = context.Render<ArchiveDocumentPage>(
            p => p.Add(c => c.Id, document.Id).AddCascadingValue(authentication));
        nonOwnerPage.WaitForAssertion(() => Assert.Contains("Synthetic shared document", nonOwnerPage.Markup, StringComparison.Ordinal));
        Assert.Empty(nonOwnerPage.FindAll("#document-visibility"));

        nonOwnerPage.Dispose();
        authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(owner)));
        var ownerPage = context.Render<ArchiveDocumentPage>(
            p => p.Add(c => c.Id, document.Id).AddCascadingValue(authentication));
        ownerPage.WaitForAssertion(() => Assert.NotEmpty(ownerPage.FindAll("#document-visibility")));

        await ownerPage.Find("#document-visibility").ChangeAsync("false");

        ownerPage.WaitForAssertion(() => Assert.Contains("Visibility saved.", ownerPage.Markup, StringComparison.Ordinal));
        await using var after = await databases.CreateDbContextAsync(Ct);
        var changed = await after.Documents.Include(d => d.Corrections).SingleAsync(Ct);
        Assert.False(changed.HouseholdVisible);
        Assert.Equal(2, changed.Revision);
        Assert.Single(changed.Corrections);
        Assert.Contains("Visibility changed", ownerPage.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Private_archive_page_and_assets_are_indistinguishable_from_missing_documents()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await AddTestAccountsAsync(databases);
        var writer = app.Services.GetRequiredService<DocumentWriter>();
        using var original = new MemoryStream(Bytes.ToArray());
        var id = await writer.FileAsync(new DocumentFiling(
            new("synthetic-import", "private", 1), 43, "Private specimen",
            [new(1, 1, [])],
            [new(DocumentAssetKind.Original, "application/pdf", original, [])])
        { HouseholdVisible = false }, Ct);
        var assetId = await GetAssetIdAsync(databases, id);
        using var client = app.CreateClient();

        var page = await client.GetStringAsync(new Uri($"/archive/{id}", UriKind.Relative), Ct);
        using var file = await client.GetAsync(new Uri($"/archive/{id}/assets/{assetId}", UriKind.Relative), Ct);

        Assert.Contains("Document not found", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Private specimen", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
    }

    [Fact]
    public async Task Thumbnail_is_small_private_and_rechecks_access_after_warming()
    {
        await using var app = new KennyWebFactory(Settings);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await AddTestAccountsAsync(databases);
        var writer = app.Services.GetRequiredService<DocumentWriter>();
        var source = FakePages.Jpeg(1, 150, "RGB24");
        using var original = new MemoryStream(Bytes.ToArray());
        using var preview = new MemoryStream(source);
        var id = await writer.FileAsync(new DocumentFiling(
            new("test", "shared-thumbnail", 1), 43, "Synthetic",
            [new(1, 1, [])],
            [
                new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)]),
                new(DocumentAssetKind.Preview, "image/jpeg", preview, [new(1, 1)]),
            ])
        { HouseholdVisible = true }, Ct);
        var reader = new DocumentReader(databases);
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var details = Assert.IsType<DocumentDetails>(await reader.GetAsync(id, caller, Ct));
        var previewAsset = details.Assets.Single(a => a.Kind == DocumentAssetKind.Preview);
        var originalAsset = details.Assets.Single(a => a.Kind == DocumentAssetKind.Original);
        using var client = app.CreateClient();
        var route = $"/archive/{id}/assets/{previewAsset.Id}/thumbnail";
        using (var response = await client.GetAsync(new Uri(route, UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.True(response.Headers.CacheControl?.Private);
            Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
            Assert.True(bytes.Length < source.Length / 3);
            using var image = new MagickImage(bytes);
            Assert.InRange(image.Width, 1u, 240u);
            Assert.InRange(image.Height, 1u, 320u);
        }
        using var originalThumbnail = await client.GetAsync(
            new Uri($"/archive/{id}/assets/{originalAsset.Id}/thumbnail", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, originalThumbnail.StatusCode);
        Assert.Null(await reader.GetAssetAsync(id, previewAsset.Id, caller with { SecurityStamp = "stale" }, Ct));
        Assert.Null(await reader.GetAssetAsync(Guid.NewGuid(), previewAsset.Id, caller, Ct));
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            var document = await db.Documents.SingleAsync(d => d.Id == id, Ct);
            document.HouseholdVisible = false;
            await db.SaveChangesAsync(Ct);
        }
        using var revoked = await client.GetAsync(new Uri(route, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
    }

    static async Task AddTestAccountsAsync(IDbContextFactory<KennyDb> databases)
    {
        await using var db = await databases.CreateDbContextAsync(Ct);
        db.Accounts.AddRange(
            new Account
            {
                Id = 42,
                Username = TestUser.Username,
                NormalizedUsername = "TESTER",
                DisplayName = "Test User",
                IsAdmin = true,
                SecurityStamp = "test"
            },
            new Account
            {
                Id = 43,
                Username = "other",
                NormalizedUsername = "OTHER",
                DisplayName = "Other User",
                SecurityStamp = "other"
            });
        await db.SaveChangesAsync(Ct);
    }

    static async Task<Guid> GetAssetIdAsync(IDbContextFactory<KennyDb> databases, Guid id)
    {
        await using var db = await databases.CreateDbContextAsync(Ct);
        return await db.Set<DocumentAsset>().Where(a => a.DocumentId == id).Select(a => a.Id).SingleAsync(Ct);
    }
}
