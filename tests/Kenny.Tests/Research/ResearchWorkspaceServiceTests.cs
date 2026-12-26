using System.IO.Compression;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Research;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Research;

public sealed class ResearchWorkspaceServiceTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Saved_filters_grouping_and_selection_resume_per_account_without_draft_jobs()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddAccountAsync(database, 1, "owner");
        var other = await AddAccountAsync(database, 2, "other");
        await AddDocumentsAsync(database, owner,
            ("Alpha", "Association A", "Synthetic research needle"),
            ("Beta", "Association B", "Synthetic research needle"));
        await AddDraftJobAsync(database, owner);
        var first = Service(database, folder.Path);
        var alpha = await FindIdAsync(database, "Alpha");

        var saved = Assert.IsType<ResearchWorkspaceSnapshot>(await first.SaveAsync(new()
        {
            Filters = new DocumentSearchRequest { Text = "research needle", Sort = DocumentSearchSort.Title },
            SelectedIds = [alpha],
            GroupBy = ResearchGroupBy.Type,
            View = ResearchView.List,
        }, Session(owner), Ct));
        Assert.Equal(["Association A", "Association B"], saved.Groups.Select(g => g.Label));
        Assert.All(saved.Groups.SelectMany(g => g.Previews), preview =>
            Assert.DoesNotContain("draft", preview.Title, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([alpha], saved.State.SelectedIds);

        var resumed = await Service(database, folder.Path).GetAsync(Session(owner), Ct);
        var resumedSnapshot = Assert.IsType<ResearchWorkspaceSnapshot>(resumed);
        Assert.Equal("research needle", resumedSnapshot.State.Filters.Text);
        Assert.Equal(DocumentSearchSort.Title, resumedSnapshot.State.Filters.Sort);
        Assert.Equal(ResearchGroupBy.Type, resumedSnapshot.State.GroupBy);
        Assert.Equal(ResearchView.List, resumedSnapshot.State.View);
        Assert.Equal([alpha], resumedSnapshot.State.SelectedIds);

        var independent = Assert.IsType<ResearchWorkspaceSnapshot>(
            await Service(database, folder.Path).GetAsync(Session(other), Ct));
        Assert.Null(independent.State.Filters.Text);
        Assert.Empty(independent.State.SelectedIds);
        Assert.Equal(ResearchGroupBy.None, independent.State.GroupBy);
        Assert.Equal(ResearchView.Grid, independent.State.View);
        Assert.Equal(0, independent.ResultCount);

        var legacy = Assert.IsType<ResearchWorkspaceSnapshot>(await first.SaveAsync(new()
        {
            GroupBy = ResearchGroupBy.Correspondent,
            SelectedIds = [alpha],
        }, Session(owner), Ct));
        Assert.Equal(ResearchGroupBy.None, legacy.State.GroupBy);
        Assert.Equal(ResearchGroupBy.None, Assert.IsType<ResearchWorkspaceSnapshot>(
            await first.GetAsync(Session(owner), Ct)).State.GroupBy);
        await using (var db = database.CreateDbContext())
        {
            var stored = await db.ResearchWorkspaces.SingleAsync(w => w.AccountId == owner.Id, Ct);
            stored.StateJson = JsonSerializer.Serialize(new { groupBy = "Correspondent", selectedIds = new[] { alpha } });
            await db.SaveChangesAsync(Ct);
        }
        var migrated = Assert.IsType<ResearchWorkspaceSnapshot>(await first.GetAsync(Session(owner), Ct));
        Assert.Equal(ResearchGroupBy.None, migrated.State.GroupBy);
        Assert.Equal([alpha], migrated.State.SelectedIds);
        await using (var db = database.CreateDbContext())
        {
            var stored = await db.ResearchWorkspaces.SingleAsync(w => w.AccountId == owner.Id, Ct);
            using var json = JsonDocument.Parse(stored.StateJson);
            Assert.Equal("None", json.RootElement.GetProperty("groupBy").GetString());
        }
    }

    [Fact]
    public async Task Export_and_download_contain_exactly_the_persisted_visible_selection()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var owner = await AddAccountAsync(database, 1, "owner");
        var documents = await AddDocumentsWithOriginalsAsync(database, blobs, owner,
            ("Selected A", "Synthetic selected A"),
            ("Excluded", "Synthetic excluded"),
            ("Selected B", "Synthetic selected B"));
        var service = Service(database, folder.Path);
        await service.SaveAsync(new()
        {
            Filters = new DocumentSearchRequest(),
            SelectedIds = [documents["Selected B"], documents["Selected A"]],
        }, Session(owner), Ct);

        var exportResult = Assert.IsType<ResearchSelectionResult>(await service.ExportAsync(Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.Ready, exportResult.Status);
        var export = JsonSerializer.Deserialize<ResearchExport>(exportResult.Content, Json);
        Assert.NotNull(export);
        Assert.Equal([documents["Selected B"], documents["Selected A"]], export.Documents.Select(d => d.Id));
        Assert.DoesNotContain(export.Documents, d => d.Title == "Excluded");

        var downloadResult = Assert.IsType<ResearchSelectionResult>(await service.DownloadAsync(Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.Ready, downloadResult.Status);
        await using var archive = new MemoryStream(downloadResult.Content);
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        Assert.Equal(2, zip.Entries.Count);
        Assert.All(zip.Entries, entry =>
            Assert.True(entry.Name.StartsWith(documents["Selected A"].ToString("N"), StringComparison.Ordinal)
                || entry.Name.StartsWith(documents["Selected B"].ToString("N"), StringComparison.Ordinal)));
        Assert.DoesNotContain(zip.Entries, entry =>
            entry.Name.StartsWith(documents["Excluded"].ToString("N"), StringComparison.Ordinal));
        var contents = new List<byte[]>();
        foreach (var entry in zip.Entries)
        {
            await using var stream = entry.Open();
            using var content = new MemoryStream();
            await stream.CopyToAsync(content, Ct);
            contents.Add(content.ToArray());
        }
        Assert.Contains(contents, content =>
            content.AsSpan().SequenceEqual("Synthetic original Selected A"u8));
    }

    [Fact]
    public async Task Selection_export_refuses_to_silently_omit_a_document_that_became_invisible()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var owner = await AddAccountAsync(database, 1, "owner");
        var other = await AddAccountAsync(database, 2, "other");
        var documents = await AddDocumentsWithOriginalsAsync(database, blobs, other, ("Shared", "Synthetic shared"));
        await using (var db = database.CreateDbContext())
        {
            var shared = await db.Documents.FindAsync([documents["Shared"]], Ct);
            Assert.NotNull(shared);
            shared.HouseholdVisible = true;
            await db.SaveChangesAsync(Ct);
        }
        var service = Service(database, folder.Path);
        await service.SaveAsync(new() { SelectedIds = [documents["Shared"]] }, Session(owner), Ct);
        await using (var db = database.CreateDbContext())
        {
            var shared = await db.Documents.FindAsync([documents["Shared"]], Ct);
            Assert.NotNull(shared);
            shared.HouseholdVisible = false;
            await db.SaveChangesAsync(Ct);
        }

        var result = Assert.IsType<ResearchSelectionResult>(await service.ExportAsync(Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.SelectionChanged, result.Status);
        Assert.Empty(result.Content);

        var download = Assert.IsType<ResearchSelectionResult>(await service.DownloadAsync(Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.SelectionChanged, download.Status);
        Assert.Empty(download.Content);
    }

    [Fact]
    public async Task Duplicate_legacy_selection_is_normalized_before_export_and_download()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var owner = await AddAccountAsync(database, 1, "owner");
        var documents = await AddDocumentsWithOriginalsAsync(database, blobs, owner, ("Selected", "Synthetic selected"));
        var selected = documents["Selected"];
        await using (var db = database.CreateDbContext())
        {
            var state = JsonSerializer.Serialize(new ResearchWorkspaceState
            {
                SelectedIds = [selected, selected],
            }, Json);
            db.ResearchWorkspaces.Add(new ResearchWorkspace
            {
                AccountId = owner.Id,
                StateJson = state,
                Changed = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero),
            });
            await db.SaveChangesAsync(Ct);
        }
        var service = Service(database, folder.Path);

        var export = Assert.IsType<ResearchSelectionResult>(await service.ExportAsync(Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.Ready, export.Status);
        var payload = Assert.IsType<ResearchExport>(JsonSerializer.Deserialize<ResearchExport>(export.Content, Json));
        Assert.Equal([selected], payload.Documents.Select(document => document.Id));

        var download = Assert.IsType<ResearchSelectionResult>(await service.DownloadAsync(Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.Ready, download.Status);
        await using var archive = new MemoryStream(download.Content);
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        Assert.Single(zip.Entries);
    }

    static ResearchWorkspaceService Service(TestDatabase database, string root) =>
        new(database, new DocumentSearch(database), new ArchiveBlobStore(root),
            new FixedTime(new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)));

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);

    static async Task<Account> AddAccountAsync(TestDatabase database, int id, string username)
    {
        await using var db = database.CreateDbContext();
        var account = new Account
        {
            Id = id,
            Username = username,
            NormalizedUsername = username.ToUpperInvariant(),
            DisplayName = username,
            SecurityStamp = username + "-stamp",
            Created = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
            Changed = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account;
    }

    static async Task AddDocumentsAsync(
        TestDatabase database, Account owner, params (string Title, string Correspondent, string Text)[] values)
    {
        await using var db = database.CreateDbContext();
        foreach (var (index, value) in values.Index())
        {
            var document = new Document
            {
                Id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(index + 1), (byte)(index + 1)),
                OwnerId = owner.Id,
                Source = "synthetic-research",
                SourceItemId = value.Title,
                Title = value.Title,
                Correspondent = new Correspondent { Name = value.Correspondent },
                Type = new DocumentType { Name = value.Correspondent },
            };
            var page = new DocumentPage
            {
                Number = 1,
                SourceNumber = 1,
            };
            page.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Embedded, Text = value.Text });
            document.Pages.Add(page);
            db.Documents.Add(document);
        }
        await db.SaveChangesAsync(Ct);
    }

    static async Task AddDraftJobAsync(TestDatabase database, Account owner)
    {
        await using var db = database.CreateDbContext();
        db.Jobs.Add(new Job
        {
            Id = new string('a', 32),
            User = owner.Username,
            Scanner = "Synthetic scanner",
            Preset = "Synthetic preset",
            State = JobState.Review,
            Created = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
            Updated = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
        });
        await db.SaveChangesAsync(Ct);
    }

    static async Task<Dictionary<string, Guid>> AddDocumentsWithOriginalsAsync(
        TestDatabase database, ArchiveBlobStore blobs, Account owner, params (string Title, string Text)[] values)
    {
        await using var db = database.CreateDbContext();
        var documents = new Dictionary<string, Guid>();
        foreach (var (index, value) in values.Index())
        {
            await using var bytes = new MemoryStream(
                System.Text.Encoding.UTF8.GetBytes("Synthetic original " + value.Title));
            var sha256 = await blobs.StoreOriginalAsync(bytes, Ct);
            var id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(index + 10), (byte)(index + 10));
            var document = new Document
            {
                Id = id,
                OwnerId = owner.Id,
                Source = "synthetic-research",
                SourceItemId = value.Title,
                Title = value.Title,
            };
            var page = new DocumentPage
            {
                Number = 1,
                SourceNumber = 1,
            };
            page.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Embedded, Text = value.Text });
            document.Pages.Add(page);
            document.Assets.Add(new DocumentAsset
            {
                Kind = DocumentAssetKind.Original,
                Sha256 = sha256,
                MediaType = "application/pdf",
            });
            documents.Add(value.Title, id);
            db.Documents.Add(document);
        }
        await db.SaveChangesAsync(Ct);
        return documents;
    }

    static async Task<Guid> FindIdAsync(TestDatabase database, string title)
    {
        await using var db = database.CreateDbContext();
        return await db.Documents.Where(d => d.Title == title).Select(d => d.Id).SingleAsync(Ct);
    }
}
