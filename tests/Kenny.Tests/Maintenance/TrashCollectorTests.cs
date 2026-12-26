using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.FakeScanner;
using Kenny.Tests.Data;
using Kenny.Tests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Maintenance;

public sealed class TrashCollectorTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    const string Confirm = TrashCollector.Confirmation;

    [Fact]
    public async Task Collection_interrupts_an_embedding_request_and_indexing_resumes_without_deferral()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync("admin", true);
        var removed = await fixture.FileAsync(admin, new("test", "removed", 1), "synthetic removed"u8.ToArray(), 1, []);
        await fixture.TrashAsync(removed);
        var kept = await fixture.FileAsync(admin, new("test", "kept", 1), "synthetic kept"u8.ToArray(), 2, []);
        var preview = await fixture.Collector.PreviewAsync(admin, Ct);
        Assert.NotNull(preview);

        using var generator = new InterruptibleEmbeddingGenerator();
        var tasks = new AiTaskEmbeddings(generator, fixture.Spending, fixture.KennyOptionsMonitor);
        var clock = new FixedTime(DateTimeOffset.UtcNow);
        var index = new DocumentEmbeddingIndex(fixture.Database, tasks, clock);
        using var warmer = new DocumentEmbeddingWarmer(index, clock, fixture.Gate, NullLogger<DocumentEmbeddingWarmer>.Instance);
        using var sweepCancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sweep = warmer.SweepAsync(sweepCancellation.Token);
        try
        {
            await generator.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            var result = await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct);
            Assert.Equal(TrashCollectionStatus.Completed, result.Status);
            Assert.Equal(1, result.Documents);
            Assert.Equal(1, await sweep.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.Equal(2, generator.Calls);
            await using var db = fixture.Database.CreateDbContext();
            Assert.Equal(kept, Assert.Single(await db.Documents.Select(d => d.Id).ToListAsync(Ct)));
            Assert.Equal(2, await db.DocumentEmbeddings.CountAsync(e => e.DocumentId == kept, Ct));
            var costs = await db.Costs.Where(c => c.Kind == CostKind.Embedding && c.Model == InterruptibleEmbeddingGenerator.Model)
                .OrderBy(c => c.Id).ToListAsync(Ct);
            Assert.Collection(costs, interrupted =>
            {
                Assert.True(interrupted.Reserved);
                Assert.True(interrupted.MicroUsd > 0);
            }, completed => Assert.False(completed.Reserved));
        }
        finally
        {
            await sweepCancellation.CancelAsync();
            try
            {
                await sweep;
            }
            catch (OperationCanceledException) when (sweepCancellation.IsCancellationRequested)
            {
                // Release the synthetic request even when collection fails.
            }
        }
    }

    sealed class InterruptibleEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public const string Model = "synthetic-embed";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (++Calls == 1)
            {
                Started.SetResult();
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(cancellationToken);
            }

            var vector = new float[1024];
            vector[0] = 1;
            return new(values.Select(_ => new Embedding<float>(vector))) { Usage = new() { InputTokenCount = 10 } };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata)
                ? new EmbeddingGeneratorMetadata("Mistral", null, Model, 1024)
                : null;
        public void Dispose() { }
    }

    [Fact]
    public async Task A_run_removes_only_the_trash_its_own_jobs_and_files_nothing_else_refers_to()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync("admin", true);
        var jobOriginal = await fixture.Blobs.StoreOriginalAsync(new MemoryStream("synthetic job original"u8.ToArray()), Ct);
        var onlyJob = await fixture.AddJobAsync(JobState.Done, jobOriginal);
        var sharedJob = await fixture.AddJobAsync(JobState.Done);
        var processingOriginal = "synthetic processing original"u8.ToArray();
        var processingJob = await fixture.AddJobAsync(JobState.Processing, Sha256Of(processingOriginal));

        var trashed = await fixture.FileAsync(admin, new("scan", onlyJob, 1), "synthetic shared"u8.ToArray(), 1,
            [onlyJob]);
        var kept = await fixture.FileAsync(admin, new("test", "kept", 1), "synthetic shared"u8.ToArray(), 2,
            [sharedJob]);
        var inUse = await fixture.FileAsync(admin, new("test", "in-use", 1), processingOriginal, 3, [sharedJob]);
        var unrelated = await fixture.Blobs.StoreOriginalAsync(new MemoryStream("synthetic unrelated"u8.ToArray()), Ct);
        var trashedDerivative = await fixture.DerivativeOfAsync(trashed);
        await new ArchiveThumbnails(fixture.Blobs).GetAsync(trashedDerivative, Ct);
        var keptDerivative = await fixture.DerivativeOfAsync(kept);
        var session = await fixture.AddMaintenanceSessionAsync(admin, trashed, kept);
        await fixture.Spending.RecordAsync("synthetic", CostKind.Chat, 1, 0.25m, Ct);
        var spent = (await fixture.Spending.SummaryAsync(Ct)).TodayUsd;
        await fixture.TrashAsync(trashed, inUse);

        var preview = await fixture.Collector.PreviewAsync(admin, Ct);
        Assert.NotNull(preview);
        Assert.Equal(new TrashCollectionPreview(2, 1, 0, preview.LatestTrashedAt), preview);

        var result = await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct);

        Assert.Equal(TrashCollectionStatus.Completed, result.Status);
        Assert.Equal(2, result.Documents);
        Assert.Equal(1, result.Jobs);
        Assert.Equal(0, result.Leftovers);
        await using (var db = fixture.Database.CreateDbContext())
        {
            Assert.Equal([kept], await db.Documents.Select(d => d.Id).ToListAsync(Ct));
            Assert.Equal(new[] { processingJob, sharedJob }.Order(), (await db.Jobs.Select(j => j.Id).ToListAsync(Ct)).Order());
            Assert.Empty(await db.PendingRemovals.ToListAsync(Ct));
            Assert.Equal(2, await db.DeletedDocumentSources.CountAsync(Ct));
        }
        Assert.False(Directory.Exists(fixture.JobFolder(onlyJob)));
        Assert.True(Directory.Exists(fixture.JobFolder(sharedJob)));
        Assert.True(Directory.Exists(fixture.JobFolder(processingJob)));
        Assert.True(File.Exists(fixture.Original(Sha256Of("synthetic shared"u8.ToArray()))));
        Assert.True(File.Exists(fixture.Original(Sha256Of(processingOriginal))));
        Assert.True(File.Exists(fixture.Original(unrelated)));
        Assert.False(File.Exists(fixture.Original(jobOriginal)));
        Assert.False(File.Exists(fixture.Derivative(trashedDerivative)));
        Assert.False(File.Exists(Path.Combine(fixture.Options.Archive.Folder, "thumbnails-v1", trashedDerivative)));
        Assert.True(File.Exists(fixture.Derivative(keptDerivative)));
        Assert.Equal(spent, (await fixture.Spending.SummaryAsync(Ct)).TodayUsd);

        var loaded = await fixture.Sessions.GetAsync(session, admin, Ct);
        Assert.NotNull(loaded);
        Assert.Equal(MaintenanceSessionState.Active, loaded.State);
        Assert.Equal([kept], Assert.Single(loaded.Items).DocumentIds);

        await Assert.ThrowsAsync<DocumentSourcePermanentlyDeletedException>(() =>
            fixture.FileAsync(admin, new("scan", onlyJob, 1), "synthetic shared"u8.ToArray(), 4, []));
        var newJob = JobFolders.NewId();
        await fixture.FileAsync(admin, new("scan", newJob, 1), processingOriginal, 5, []);
        Assert.Equal(TrashCollectionStatus.Completed,
            (await fixture.Collector.RunAsync(admin, Confirm, 0, null, Ct)).Status);
    }

    [Fact]
    public async Task Collection_marks_only_the_removed_documents_filed_import_checkpoints()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync("admin", true);
        const string source = "synthetic-import";
        var bytes = "synthetic original"u8.ToArray();
        var removed = await fixture.FileAsync(admin, new(source, "1", 1), bytes, 1, []);
        var kept = await fixture.FileAsync(admin, new(source, "2", 1), bytes, 2, []);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var import = new PaperlessImportJob
        {
            OwnerId = admin.Id,
            SourceNamespace = source,
            PlanSha256 = new string('a', 64),
            State = PaperlessImportJobState.Completed,
            ExpectedSourceRows = 2,
            ExpectedDocuments = 2,
            Created = now,
            Updated = now,
        };
        import.Checkpoints.Add(Checkpoint("1", removed));
        import.Checkpoints.Add(Checkpoint("2", kept));
        await using (var db = fixture.Database.CreateDbContext())
        {
            db.PaperlessImportJobs.Add(import);
            await db.SaveChangesAsync(Ct);
        }
        await fixture.TrashAsync(removed);
        var preview = Assert.IsType<TrashCollectionPreview>(await fixture.Collector.PreviewAsync(admin, Ct));

        var result = await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct);

        Assert.Equal(TrashCollectionStatus.Completed, result.Status);
        await using var after = fixture.Database.CreateDbContext();
        var checkpoints = await after.Set<PaperlessImportCheckpoint>().Where(c => c.JobId == import.Id)
            .OrderBy(c => c.SourceItemId).ToArrayAsync(Ct);
        Assert.Collection(checkpoints,
            deleted =>
            {
                Assert.Equal("1", deleted.SourceItemId);
                Assert.Equal(PaperlessImportCheckpointState.PermanentlyDeleted, deleted.State);
                Assert.Null(deleted.DocumentId);
            },
            remaining =>
            {
                Assert.Equal("2", remaining.SourceItemId);
                Assert.Equal(PaperlessImportCheckpointState.Filed, remaining.State);
                Assert.Equal(kept, remaining.DocumentId);
                Assert.Equal(1, remaining.Attempts);
                Assert.Equal(import.Checkpoints[1].Completed, remaining.Completed);
            });

        PaperlessImportCheckpoint Checkpoint(string item, Guid document) => new()
        {
            SourceItemId = item,
            ExpectedSha256 = Sha256Of(bytes),
            State = PaperlessImportCheckpointState.Filed,
            DocumentId = document,
            Attempts = 1,
            Completed = now,
        };
    }

    [Fact]
    public async Task Refused_busy_and_changed_runs_change_nothing()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync("admin", true);
        var user = await fixture.CreateUserAsync("user", false);
        var job = await fixture.AddJobAsync(JobState.Done);
        var document = await fixture.FileAsync(user, new("scan", job, 1), "synthetic original"u8.ToArray(), 1, [job]);
        await fixture.TrashAsync(document);
        var preview = await fixture.Collector.PreviewAsync(admin, Ct);
        Assert.NotNull(preview);
        Assert.Null(await fixture.Collector.PreviewAsync(user, Ct));
        Assert.Null(await fixture.Collector.PreviewAsync(admin with { SecurityStamp = "stale" }, Ct));

        Assert.Equal(TrashCollectionStatus.Refused,
            (await fixture.Collector.RunAsync(user, Confirm, preview.Documents, preview.LatestTrashedAt, Ct)).Status);
        Assert.Equal(TrashCollectionStatus.Refused,
            (await fixture.Collector.RunAsync(admin, "empty trash", preview.Documents, preview.LatestTrashedAt, Ct)).Status);
        Assert.Equal(TrashCollectionStatus.Refused, (await fixture.Collector.RunAsync(
            admin with { SecurityStamp = "stale" }, Confirm, preview.Documents, preview.LatestTrashedAt, Ct)).Status);
        using (await fixture.Gate.EnterAsync(Ct))
        {
            Assert.Equal(TrashCollectionStatus.Busy,
                (await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct)).Status);
        }
        await using (await DatabaseLease.AcquireAsync(fixture.Database.Connection, Ct))
        {
            Assert.Equal(TrashCollectionStatus.Busy,
                (await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct)).Status);
        }
        Assert.Equal(TrashCollectionStatus.Changed,
            (await fixture.Collector.RunAsync(admin, Confirm, preview.Documents + 1, preview.LatestTrashedAt, Ct)).Status);
        var latest = Assert.NotNull(preview.LatestTrashedAt);
        Assert.Equal(TrashCollectionStatus.Changed, (await fixture.Collector.RunAsync(
            admin, Confirm, preview.Documents, latest.AddSeconds(-1), Ct)).Status);

        await using (var db = fixture.Database.CreateDbContext())
        {
            Assert.True(await db.Documents.AnyAsync(d => d.Id == document, Ct));
            Assert.True(await db.Jobs.AnyAsync(j => j.Id == job, Ct));
            Assert.Empty(await db.DeletedDocumentSources.ToListAsync(Ct));
            Assert.Empty(await db.PendingRemovals.ToListAsync(Ct));
        }
        Assert.True(Directory.Exists(fixture.JobFolder(job)));
        Assert.True(File.Exists(fixture.Original(Sha256Of("synthetic original"u8.ToArray()))));
        Assert.Equal(TrashCollectionStatus.Completed,
            (await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct)).Status);
        Assert.False(File.Exists(fixture.Original(Sha256Of("synthetic original"u8.ToArray()))));

        // The same bytes uploaded again as a new job are filed normally; only the removed source is tombstoned.
        await fixture.FileAsync(user, new("scan", JobFolders.NewId(), 1), "synthetic original"u8.ToArray(), 1, []);
        Assert.True(File.Exists(fixture.Original(Sha256Of("synthetic original"u8.ToArray()))));
    }

    [Fact]
    public async Task A_file_that_cannot_be_deleted_stays_recorded_until_a_later_run_removes_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root",
            "This test requires Unix folder permissions that bind the current user.");
        if (OperatingSystem.IsWindows())
            return; // Unreachable after the skip; tells the platform analyzer that the Unix file modes are safe.
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync("admin", true);
        var document = await fixture.FileAsync(admin, new("test", "1", 1), "synthetic original"u8.ToArray(), 1, []);
        var original = fixture.Original(Sha256Of("synthetic original"u8.ToArray()));
        await fixture.TrashAsync(document);
        var preview = await fixture.Collector.PreviewAsync(admin, Ct);
        Assert.NotNull(preview);
        var originals = Path.Combine(fixture.Options.Archive.Folder, "originals");
        var mode = File.GetUnixFileMode(originals);
        TrashCollectionResult result;
        File.SetUnixFileMode(originals, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            result = await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct);
        }
        finally
        {
            File.SetUnixFileMode(originals, mode);
        }

        Assert.Equal(TrashCollectionStatus.CompletedWithLeftovers, result.Status);
        Assert.Equal(1, result.Leftovers);
        Assert.True(File.Exists(original));
        var leftovers = await fixture.Collector.PreviewAsync(admin, Ct);
        Assert.NotNull(leftovers);
        Assert.Equal(new TrashCollectionPreview(0, 0, 1, null), leftovers);
        Assert.True(leftovers.HasWork);

        var finished = await fixture.Collector.RunAsync(admin, Confirm, 0, null, Ct);

        Assert.Equal(TrashCollectionStatus.Completed, finished.Status);
        Assert.Equal(1, finished.Files);
        Assert.False(File.Exists(original));
    }

    [Fact]
    public async Task Records_left_by_an_interrupted_run_are_finished_but_a_file_in_use_again_is_kept()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync("admin", true);
        var orphan = await fixture.Blobs.StoreOriginalAsync(new MemoryStream("synthetic orphan"u8.ToArray()), Ct);
        var reused = "synthetic reused"u8.ToArray();
        await fixture.FileAsync(admin, new("test", "1", 1), reused, 1, []);
        var orphanFolder = JobFolders.NewId();
        Directory.CreateDirectory(fixture.JobFolder(orphanFolder));
        await using (var db = fixture.Database.CreateDbContext())
        {
            db.PendingRemovals.AddRange(
                new PendingRemoval { Kind = PendingRemovalKind.Original, Key = orphan, Recorded = DateTimeOffset.UtcNow },
                new PendingRemoval { Kind = PendingRemovalKind.Original, Key = Sha256Of(reused), Recorded = DateTimeOffset.UtcNow },
                new PendingRemoval { Kind = PendingRemovalKind.JobFolder, Key = orphanFolder, Recorded = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(new TrashCollectionPreview(0, 0, 3, null), await fixture.Collector.PreviewAsync(admin, Ct));

        var result = await fixture.Collector.RunAsync(admin, Confirm, 0, null, Ct);

        Assert.Equal(TrashCollectionStatus.Completed, result.Status);
        Assert.Equal(2, result.Files);
        Assert.False(File.Exists(fixture.Original(orphan)));
        Assert.False(Directory.Exists(fixture.JobFolder(orphanFolder)));
        Assert.True(File.Exists(fixture.Original(Sha256Of(reused))));
        await using var after = fixture.Database.CreateDbContext();
        Assert.Empty(await after.PendingRemovals.ToListAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_job_folder_with_a_link_inside_or_above_it_is_kept_as_a_leftover(bool linkAbove)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "This test requires Unix symbolic links.");
        await using var fixture = new Fixture();
        using var outside = new TempFolder();
        var admin = await fixture.CreateUserAsync("admin", true);
        var job = await fixture.AddJobAsync(JobState.Done);
        var document = await fixture.FileAsync(admin, new("scan", job, 1), "synthetic original"u8.ToArray(), 1, [job]);
        await fixture.TrashAsync(document);
        var target = Path.Combine(outside.Path, "synthetic");
        if (linkAbove)
        {
            var root = Path.GetDirectoryName(fixture.JobFolder(job));
            Assert.NotNull(root);
            var alternateRoot = Path.Combine(outside.Path, "jobs");
            Directory.Move(root, alternateRoot);
            Directory.CreateSymbolicLink(root, alternateRoot);
            target = Path.Combine(alternateRoot, job, "synthetic");
        }
        else
        {
            File.CreateSymbolicLink(Path.Combine(fixture.JobFolder(job), "link"), target);
        }
        await File.WriteAllTextAsync(target, "synthetic", Ct);
        var preview = await fixture.Collector.PreviewAsync(admin, Ct);
        Assert.NotNull(preview);

        var result = await fixture.Collector.RunAsync(admin, Confirm, preview.Documents, preview.LatestTrashedAt, Ct);

        Assert.Equal(TrashCollectionStatus.CompletedWithLeftovers, result.Status);
        Assert.True(File.Exists(target));
        Assert.True(Directory.Exists(fixture.JobFolder(job)));
    }

    static string Sha256Of(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    sealed class Fixture : IAsyncDisposable
    {
        readonly TempFolder _folder = new();
        readonly KennyWebFactory _app;

        public Fixture()
        {
            Database = PostgresFixture.Instance.CreateDatabase();
            var settings = Database.Settings.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
            settings["Kenny:Jobs:Folder"] = Path.Combine(_folder.Path, "jobs");
            settings["Kenny:Archive:Folder"] = Path.Combine(_folder.Path, "archive");
            settings["Kenny:Mistral:KeyFile"] = Path.Combine(_folder.Path, "missing-mistral-key");
            settings["Kenny:SignIn:KeyFolder"] = Path.Combine(_folder.Path, "keys");
            var context = Path.Combine(_folder.Path, "context.json");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json"), context);
            settings["Kenny:Context:File"] = context;
            _app = new KennyWebFactory(settings, environment: "Production");
            var services = _app.Services;
            Options = services.GetRequiredService<IOptions<KennyOptions>>().Value;
            KennyOptionsMonitor = services.GetRequiredService<IOptionsMonitor<KennyOptions>>();
            Accounts = services.GetRequiredService<AccountService>();
            Collector = services.GetRequiredService<TrashCollector>();
            Gate = services.GetRequiredService<OperationGate>();
            Blobs = services.GetRequiredService<ArchiveBlobStore>();
            Spending = services.GetRequiredService<Spending>();
            Sessions = services.GetRequiredService<MaintenanceSessionService>();
            Writer = new DocumentWriter(Database, Blobs, TimeProvider.System);
        }

        public TestDatabase Database { get; }
        public KennyOptions Options { get; }
        public IOptionsMonitor<KennyOptions> KennyOptionsMonitor { get; }
        public AccountService Accounts { get; }
        public TrashCollector Collector { get; }
        public OperationGate Gate { get; }
        public ArchiveBlobStore Blobs { get; }
        public Spending Spending { get; }
        public MaintenanceSessionService Sessions { get; }
        public DocumentWriter Writer { get; }

        public string JobFolder(string id) => Path.Combine(Options.Jobs.Folder, id);
        public string Original(string sha256) => Path.Combine(Options.Archive.Folder, "originals", sha256);
        public string Derivative(string sha256) => Path.Combine(Options.Archive.Folder, "derivatives", sha256);

        public async Task<SignedInUser> CreateUserAsync(string username, bool admin)
        {
            var user = (await Accounts.CreateAsync(username, null, "synthetic-password-1", admin, null, Ct)).Account;
            Assert.NotNull(user);
            return user;
        }

        public async Task<string> AddJobAsync(JobState state, string? originalSha256 = null)
        {
            var id = JobFolders.NewId();
            Directory.CreateDirectory(JobFolder(id));
            await File.WriteAllTextAsync(Path.Combine(JobFolder(id), "page-001.jpg"), "synthetic", Ct);
            await using var db = Database.CreateDbContext();
            db.Jobs.Add(new Job
            {
                Id = id,
                User = "admin",
                Scanner = "fake",
                Preset = "fake",
                State = state,
                OriginalSha256 = originalSha256,
            });
            await db.SaveChangesAsync(Ct);
            return id;
        }

        public async Task<Guid> FileAsync(SignedInUser owner, DocumentDetails.SourceLink source, byte[] original,
            int previewPage, IReadOnlyList<string> jobIds)
        {
            using var originalStream = new MemoryStream(original);
            using var preview = new MemoryStream(FakePages.Jpeg(previewPage, 75, "RGB24"));
            return await Writer.FileAsync(new DocumentFiling(source, owner.Id, "Synthetic",
                [new(1, 1, [new(PageTextEngine.Tesseract, "Synthetic text")])],
                [
                    new(DocumentAssetKind.Original, "application/pdf", originalStream, [new(1, 1)]),
                    new(DocumentAssetKind.Preview, "image/jpeg", preview, [new(1, 1)]),
                ])
            { JobIds = jobIds }, Ct);
        }

        public async Task<string> DerivativeOfAsync(Guid document)
        {
            await using var db = Database.CreateDbContext();
            return await db.Set<DocumentAsset>()
                .Where(a => a.DocumentId == document && a.Kind == DocumentAssetKind.Preview)
                .Select(a => a.Sha256).SingleAsync(Ct);
        }

        public async Task TrashAsync(params Guid[] ids)
        {
            await using var db = Database.CreateDbContext();
            await db.Documents.Where(d => ids.Contains(d.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.TrashedAt, DateTimeOffset.UtcNow), Ct);
        }

        public async Task<Guid> AddMaintenanceSessionAsync(SignedInUser owner, Guid removed, Guid remaining)
        {
            var session = new MaintenanceSession
            {
                OwnerId = owner.Id,
                VisibleDocumentCount = 2,
                State = MaintenanceSessionState.Active,
                Created = DateTimeOffset.UtcNow,
                Updated = DateTimeOffset.UtcNow,
            };
            var removedItem = new MaintenanceSessionItem
            {
                SuggestionId = "synthetic-removed",
                Kind = MaintenanceSuggestionKind.DuplicateOriginal,
                Impact = MaintenanceImpact.Low,
                DocumentIds = [removed, remaining],
                EvidenceJson = "[]",
                State = MaintenanceSessionItemState.Decided,
            };
            removedItem.Changes.Add(new MaintenanceSessionChange { DocumentId = removed, DraftJson = "{}" });
            session.Items.Add(removedItem);
            session.Items.Add(new MaintenanceSessionItem
            {
                SuggestionId = "synthetic-remaining",
                Kind = MaintenanceSuggestionKind.PoorOcr,
                Impact = MaintenanceImpact.Low,
                Rank = 1,
                DocumentIds = [remaining],
                EvidenceJson = "[]",
            });
            await using var db = Database.CreateDbContext();
            db.MaintenanceSessions.Add(session);
            await db.SaveChangesAsync(Ct);
            return session.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            Database.Dispose();
            _folder.Dispose();
        }
    }
}
