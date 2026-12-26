using System.Security.Cryptography;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Imaging;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;
using Kenny.Core.Settings;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Jobs;

public sealed class DoneJobBackfillTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly JsonSerializerOptions Json = new();

    [Fact]
    public async Task Replaying_a_complete_done_job_preserves_values_provenance_bytes_texts_and_folder()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var root = new TempFolder();
        var jobsFolder = Path.Combine(root.Path, "jobs");
        var archiveFolder = Path.Combine(root.Path, "archive");
        var options = Settings(jobsFolder);
        var folders = new JobFolders(Options.Create(options));
        var (owner, job) = await SeedJobAsync(database, folders, complete: true);
        var filedAt = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var time = new FixedTime(filedAt);
        var before = await FolderSnapshotAsync(folders, job.Id);

        var first = CreateBackfill(database, folders, archiveFolder, options, time);
        var report = await first.BackfillAsync(Ct);

        var entry = Assert.Single(report.Entries);
        Assert.Equal(DoneJobBackfillReport.FilingOutcome.Filed, entry.Outcome);
        Assert.Empty(entry.Issues);
        var documentId = Assert.IsType<Guid>(entry.DocumentId);
        var reader = new DocumentReader(database);
        var document = Assert.IsType<DocumentDetails>(await reader.GetAsync(documentId, Session(owner), Ct));
        Assert.Equal("Synthetic reviewed title", document.Title);
        Assert.Equal("Synthetic reviewed summary", document.Summary);
        Assert.Equal(new DateOnly(2026, 12, 1), document.DocumentDate);
        Assert.Equal("Synthetic correspondent", document.Correspondent?.Name);
        Assert.Equal("Synthetic type", document.Type?.Name);
        Assert.Equal(["Synthetic tag"], document.Tags.Select(tag => tag.Name));
        var amount = Assert.Single(document.Fields);
        Assert.Equal(12.35m, amount.Number);
        Assert.Equal("EUR", amount.Currency);
        Assert.Equal("reviewer", document.ReviewedBy);
        Assert.Equal(job.Reviewed, document.ReviewedAt);
        Assert.Equal([job.Id], document.JobIds);
        Assert.Equal(filedAt, document.FiledAt);
        Assert.Equal(["Synthetic local text", "Synthetic local blank text"], document.Pages
            .Select(page => page.Texts.Single(text => text.Engine == PageTextEngine.Tesseract).Text));
        Assert.Equal("Synthetic cloud text", document.Pages[0].Texts
            .Single(text => text.Engine == PageTextEngine.Mistral).Text);
        var blobStore = new ArchiveBlobStore(archiveFolder);
        var originals = document.Assets.Where(asset => asset.Kind == DocumentAssetKind.Original).ToList();
        Assert.Equal(2, originals.Count);
        foreach (var asset in originals)
        {
            var source = document.Pages.Single(page => page.Id == asset.Pages[0].PageId).SourceNumber;
            var expected = source == 1 ? "Synthetic original one"u8.ToArray() : "Synthetic original two"u8.ToArray();
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), asset.Sha256);
            Assert.Equal(expected, await ReadBytesAsync(await blobStore.OpenOriginalAsync(asset.Sha256, Ct)));
        }
        Assert.Equal(2, document.Assets.Count(asset => asset.Kind == DocumentAssetKind.Preview));
        Assert.Single(document.Assets, asset => asset.Kind == DocumentAssetKind.ArchivePdf);
        Assert.Equal(before, await FolderSnapshotAsync(folders, job.Id));

        var restart = CreateBackfill(database, folders, archiveFolder, options, time);
        var replay = await restart.BackfillAsync(Ct);
        var replayed = Assert.Single(replay.Entries);
        Assert.Equal(DoneJobBackfillReport.FilingOutcome.AlreadyFiled, replayed.Outcome);
        Assert.Equal(documentId, replayed.DocumentId);
        await using var db = database.CreateDbContext();
        Assert.Equal(1, await db.Documents.CountAsync(Ct));
        Assert.Equal(1, await db.Set<DocumentAsset>().Where(asset => asset.Kind == DocumentAssetKind.ArchivePdf).CountAsync(Ct));
    }

    [Fact]
    public async Task Interruption_before_commit_is_retried_without_duplicate_documents_or_blobs()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var root = new TempFolder();
        var jobsFolder = Path.Combine(root.Path, "jobs");
        var archiveFolder = Path.Combine(root.Path, "archive");
        var options = Settings(jobsFolder);
        var folders = new JobFolders(Options.Create(options));
        var (_, job) = await SeedJobAsync(database, folders, complete: true);
        var intercepted = new InterceptedFactory(database.Connection, new InterruptDocumentSave());
        var interrupted = CreateBackfill(intercepted, folders, archiveFolder, options, TimeProvider.System);

        await Assert.ThrowsAsync<IOException>(() => interrupted.BackfillAsync(Ct));
        await using (var db = database.CreateDbContext())
        {
            Assert.Equal(0, await db.Documents.CountAsync(Ct));
            Assert.Equal(0, await db.Set<DocumentAsset>().CountAsync(Ct));
        }
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(archiveFolder, "originals")));

        var restarted = CreateBackfill(database, folders, archiveFolder, options, TimeProvider.System);
        var report = await restarted.BackfillAsync(Ct);
        Assert.Equal(DoneJobBackfillReport.FilingOutcome.Filed, Assert.Single(report.Entries).Outcome);
        Assert.Equal(1, await CountDocumentsAsync(database));
        Assert.Single(Directory.GetFiles(Path.Combine(archiveFolder, "originals"), "*", SearchOption.TopDirectoryOnly),
            file => Path.GetFileName(file) == Convert.ToHexStringLower(SHA256.HashData("Synthetic original one"u8)));
        Assert.True(Directory.Exists(Path.Combine(jobsFolder, job.Id)));
    }

    [Fact]
    public async Task Missing_page_text_mapping_is_reported_without_attaching_flattened_text()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var root = new TempFolder();
        var jobsFolder = Path.Combine(root.Path, "jobs");
        var archiveFolder = Path.Combine(root.Path, "archive");
        var options = Settings(jobsFolder);
        var folders = new JobFolders(Options.Create(options));
        var (owner, job) = await SeedJobAsync(database, folders, complete: false);
        await folders.WriteTextAsync(job.Id, JobFolders.TesseractText, "Synthetic flattened text", Ct);
        await folders.WriteTextAsync(job.Id, JobFolders.MistralText, "Synthetic flattened cloud text", Ct);
        var backfill = CreateBackfill(database, folders, archiveFolder, options, TimeProvider.System);

        var report = await backfill.BackfillAsync(Ct);

        var entry = Assert.Single(report.Entries);
        Assert.Equal(DoneJobBackfillReport.FilingOutcome.Filed, entry.Outcome);
        Assert.Contains(entry.Issues, issue => issue.Code == "ocr-pages-missing");
        Assert.Contains(entry.Issues, issue => issue.Code == "page-manifest-missing");
        var document = Assert.IsType<DocumentDetails>(await new DocumentReader(database)
            .GetAsync(Assert.IsType<Guid>(entry.DocumentId), Session(owner), Ct));
        Assert.Empty(Assert.Single(document.Pages).Texts);
        Assert.Equal(DocumentAssetKind.Original, Assert.Single(document.Assets).Kind);
    }

    [Fact]
    public async Task Missing_required_original_is_reported_and_not_filed()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var root = new TempFolder();
        var jobsFolder = Path.Combine(root.Path, "jobs");
        var archiveFolder = Path.Combine(root.Path, "archive");
        var options = Settings(jobsFolder);
        var folders = new JobFolders(Options.Create(options));
        var (_, job) = await SeedJobAsync(database, folders, complete: false);
        File.Delete(folders.Page(job.Id, 1)!);
        var backfill = CreateBackfill(database, folders, archiveFolder, options, TimeProvider.System);

        var report = await backfill.BackfillAsync(Ct);

        var entry = Assert.Single(report.Entries);
        Assert.Equal(DoneJobBackfillReport.FilingOutcome.Skipped, entry.Outcome);
        Assert.Null(entry.DocumentId);
        Assert.Contains(entry.Issues, issue => issue.Severity == DoneJobBackfillReport.IssueSeverity.Required
            && issue.Code == "originals-missing");
        Assert.Equal(0, await CountDocumentsAsync(database));
        Assert.True(Directory.Exists(Path.Combine(jobsFolder, job.Id)));
    }

    [Fact]
    public async Task A_permanently_removed_scan_is_reported_and_not_filed_again()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var root = new TempFolder();
        var jobsFolder = Path.Combine(root.Path, "jobs");
        var archiveFolder = Path.Combine(root.Path, "archive");
        var options = Settings(jobsFolder);
        var folders = new JobFolders(Options.Create(options));
        var (_, job) = await SeedJobAsync(database, folders, complete: true);
        await using (var db = database.CreateDbContext())
        {
            db.DeletedDocumentSources.Add(new DeletedDocumentSource
            {
                Source = "scan",
                SourceItemId = job.Id,
                SourcePart = 1,
                DeletedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }
        var backfill = CreateBackfill(database, folders, archiveFolder, options, TimeProvider.System);

        var report = await backfill.BackfillAsync(Ct);

        var entry = Assert.Single(report.Entries);
        Assert.Equal(DoneJobBackfillReport.FilingOutcome.PermanentlyDeleted, entry.Outcome);
        Assert.Null(entry.DocumentId);
        Assert.Equal(1, report.PermanentlyDeleted);
        Assert.Equal(0, report.Filed);
        Assert.Equal(0, await CountDocumentsAsync(database));
        Assert.False(Directory.Exists(Path.Combine(archiveFolder, "originals")) &&
            Directory.EnumerateFiles(Path.Combine(archiveFolder, "originals")).Any());
    }

    static DoneJobBackfill CreateBackfill(IDbContextFactory<KennyDb> database, JobFolders folders, string archive,
        KennyOptions options, TimeProvider time)
    {
        var store = new JobStore(database, new JobEvents(), time);
        var writer = new DocumentWriter(database, new ArchiveBlobStore(archive), time);
        var contextStore = new ArchiveContextStore(database, new StaticMonitor(options), time,
            NullLogger<ArchiveContextStore>.Instance);
        var context = new ArchiveContextProvider(contextStore, new StaticMonitor(options), NullLogger<ArchiveContextProvider>.Instance);
        return new DoneJobBackfill(database, store, folders, writer, context);
    }

    static async Task<(Account Owner, Job Job)> SeedJobAsync(TestDatabase database, JobFolders folders, bool complete)
    {
        var id = JobFolders.NewId();
        var owner = new Account
        {
            Username = "synthetic-owner",
            NormalizedUsername = "SYNTHETIC-OWNER",
            SecurityStamp = "synthetic-stamp",
        };
        var reviewed = new DateTimeOffset(2026, 12, 20, 8, 30, 0, TimeSpan.Zero);
        var job = new Job
        {
            Id = id,
            User = owner.Username,
            Scanner = "Synthetic scanner",
            Preset = "synthetic",
            Mode = ScanMode.PageByPage,
            State = JobState.Done,
            Pages = complete ? 2 : 1,
            ReviewedBy = "reviewer",
            Reviewed = reviewed,
            Created = reviewed.AddMinutes(-5),
            Updated = reviewed,
        };
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(owner);
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
        }
        folders.Create(id);
        await folders.WritePageAsync(id, 1, "Synthetic original one"u8.ToArray(), "image/jpeg", Ct);
        if (complete)
            await folders.WritePageAsync(id, 2, "Synthetic original two"u8.ToArray(), "image/jpeg", Ct);
        var draft = new ReviewDraft
        {
            Revision = 3,
            Title = "Synthetic reviewed title",
            Date = "2026-12-01",
            Correspondent = "Synthetic correspondent",
            DocumentType = "Synthetic type",
            Tags = { "Synthetic tag" },
            Summary = "Synthetic reviewed summary",
            Fields = { new DraftField { Name = "Zahlungsbetrag", Value = "EUR12.35" } },
        };
        await folders.WriteAsync(id, JobFolders.ReviewDraft, JsonSerializer.SerializeToUtf8Bytes(draft, Json), Ct);
        if (!complete)
            return (owner, job);

        var pages = new[]
        {
            new EnhancedPage(1, 0, false, 0.1, false) { OriginalFile = "page-001.jpg", PreviewFile = JobFolders.EnhancedPage(1), OcrPage = 1 },
            new EnhancedPage(2, 0, false, 0.2, false) { OriginalFile = "page-002.jpg", PreviewFile = JobFolders.EnhancedPage(2), OcrPage = 2 },
        };
        await folders.WriteAsync(id, JobFolders.PagesJson, JsonSerializer.SerializeToUtf8Bytes(pages, Json), Ct);
        await folders.WriteAsync(id, JobFolders.EnhancedPage(1), "Synthetic preview one"u8.ToArray(), Ct);
        await folders.WriteAsync(id, JobFolders.EnhancedPage(2), "Synthetic preview two"u8.ToArray(), Ct);
        await folders.WriteAsync(id, JobFolders.DocumentPdf, "Synthetic archive PDF"u8.ToArray(), Ct);
        await folders.WriteAsync(id, JobFolders.TesseractPagesJson, JsonSerializer.SerializeToUtf8Bytes(new OcrPage[]
        {
            new(1, 1, "Synthetic local text"),
            new(2, 2, "Synthetic local blank text"),
        }, Json), Ct);
        await folders.WriteAsync(id, JobFolders.MistralPagesJson, JsonSerializer.SerializeToUtf8Bytes(new OcrPage[]
        {
            new(1, 1, "Synthetic cloud text"),
        }, Json), Ct);
        return (owner, job);
    }

    static KennyOptions Settings(string jobsFolder) => new()
    {
        Jobs = { Folder = jobsFolder },
        Archive = { Folder = Path.Combine(Path.GetDirectoryName(jobsFolder)!, "archive") },
        Context = { File = Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json") },
    };

    static SignedInUser Session(Account owner) =>
        new(owner.Id, owner.Username, owner.DisplayName, owner.IsAdmin, owner.SecurityStamp);

    static async Task<IReadOnlyList<(string Name, string Hash)>> FolderSnapshotAsync(JobFolders folders, string jobId)
    {
        var root = Path.Combine(folders.Root, jobId);
        var result = new List<(string, string)>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            await using var stream = File.OpenRead(file);
            result.Add((Path.GetRelativePath(root, file), Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, Ct))));
        }
        return result;
    }

    static async Task<byte[]> ReadBytesAsync(Stream stream)
    {
        await using (stream)
        {
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, Ct);
            return bytes.ToArray();
        }
    }

    static async Task<int> CountDocumentsAsync(TestDatabase database)
    {
        await using var db = database.CreateDbContext();
        return await db.Documents.CountAsync(Ct);
    }

    sealed class StaticMonitor(KennyOptions value) : IOptionsMonitor<KennyOptions>
    {
        public KennyOptions CurrentValue => value;
        public KennyOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<KennyOptions, string?> listener) => null;
    }

    sealed class InterceptedFactory(DatabaseConnection connection, SaveChangesInterceptor interceptor) : IDbContextFactory<KennyDb>
    {
        public KennyDb CreateDbContext()
        {
            var builder = new DbContextOptionsBuilder<KennyDb>();
            KennyDb.Configure(builder, connection.ConnectionString);
            builder.AddInterceptors(interceptor);
            return new KennyDb(builder.Options);
        }
    }

    sealed class InterruptDocumentSave : SaveChangesInterceptor
    {
        bool _interrupted;

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            var context = Assert.IsType<KennyDb>(eventData.Context);
            if (!_interrupted && context.ChangeTracker.Entries<Document>().Any())
            {
                _interrupted = true;
                throw new IOException("Synthetic interruption before commit.");
            }
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }
}
