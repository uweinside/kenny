using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Paperless;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Paperless;

public sealed class PaperlessImportTests
{
    const string SourceNamespace = "paperless:synthetic-p3";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_paused_import_resumes_after_restart_without_repeating_filed_documents()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithRelationships();
        var importer = Importer(database, folder.Path);

        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var first = await importer.RunNextAsync(prepared.JobId, source, Ct);
        Assert.Equal(PaperlessImportJobState.Running, first.State);
        Assert.Equal(1, first.FiledDocuments);
        Assert.Equal(1, first.PendingDocuments);
        var paused = await importer.PauseAsync(prepared.JobId, Ct);
        Assert.Equal(PaperlessImportJobState.Paused, paused.State);

        var restarted = Importer(database, folder.Path);
        var completed = await restarted.ResumeAsync(prepared.JobId, source, Ct);
        Assert.Equal(PaperlessImportJobState.Completed, completed.State);
        Assert.True(completed.IsReconciled);
        Assert.Equal(2, completed.FiledDocuments);
        Assert.Equal(completed.ExpectedOriginalReferences, completed.VerifiedOriginalReferences);
        Assert.Equal(completed.ExpectedRelationshipReferences, completed.VerifiedRelationshipReferences);
        Assert.All(completed.Checkpoints, checkpoint =>
        {
            Assert.Equal(PaperlessImportCheckpointState.Filed, checkpoint.State);
            Assert.Equal(1, checkpoint.Attempts);
        });

        var replay = await restarted.StartAsync(owner, SourceNamespace, source, Ct);
        var repeated = await restarted.ResumeAsync(replay.JobId, source, Ct);
        Assert.Equal(completed.JobId, repeated.JobId);
        Assert.Equal(2, repeated.FiledDocuments);
        Assert.All(repeated.Checkpoints, checkpoint => Assert.Equal(1, checkpoint.Attempts));
        await using var verify = database.CreateDbContext();
        Assert.Equal(2, await verify.Documents.CountAsync(Ct));
        Assert.Equal(1, await verify.Set<Correspondent>().CountAsync(Ct));
        Assert.Equal(1, await verify.Set<DocumentType>().CountAsync(Ct));
        Assert.Equal(1, await verify.Set<DocumentTag>().CountAsync(Ct));
        Assert.Equal(1, await verify.Set<DocumentField>().CountAsync(Ct));
        Assert.Empty(source.Paperless.Requests);
    }

    [Fact]
    public async Task Ai_refresh_files_generated_metadata_but_preserves_tags_and_custom_fields()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithRelationships();
        var enricher = new SyntheticEnricher();
        var importer = Importer(database, folder.Path, enricher);

        var prepared = await importer.StartAsync(owner, SourceNamespace, source, PaperlessImportMode.AiMetadata, Ct);
        var completed = await importer.RunAsync(prepared.JobId, source, Ct);

        Assert.True(completed.IsReconciled);
        Assert.Equal(2, enricher.Calls);
        await using var verify = database.CreateDbContext();
        var documents = await verify.Documents.Include(d => d.Tags).Include(d => d.Fields).Include(d => d.Pages)
            .ThenInclude(p => p.Texts).Include(d => d.Assets).OrderBy(d => d.SourceItemId).ToListAsync(Ct);
        Assert.All(documents, document =>
        {
            Assert.StartsWith("Kenny title ", document.Title, StringComparison.Ordinal);
            Assert.Equal("Kenny summary", document.Summary);
            Assert.Equal(new DateOnly(2026, 12, 24), document.DocumentDate);
            Assert.Single(document.Pages);
            Assert.Single(document.Pages[0].Texts);
            Assert.Equal(2, document.Assets.Count);
        });
        var first = documents.Single(d => d.SourceItemId
            == source.Paperless.Documents[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(["Synthetic tag"], first.Tags.Select(tag => tag.Name));
        Assert.Equal("Synthetic mapped value", Assert.Single(first.Fields).Text);
        Assert.DoesNotContain(await verify.Set<DocumentTag>().Select(tag => tag.Name).ToListAsync(Ct),
            tag => tag.StartsWith("Kenny proposed tag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ai_refresh_does_not_repeat_paid_work_after_a_filing_before_checkpoint_loss()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var enricher = new SyntheticEnricher();
        var importer = Importer(database, folder.Path, enricher);
        var prepared = await importer.StartAsync(
            owner, SourceNamespace, source, PaperlessImportMode.AiMetadata, Ct);

        await importer.RunNextAsync(prepared.JobId, source, Ct);
        Assert.Equal(1, enricher.Calls);
        await using (var db = database.CreateDbContext())
        {
            var checkpoint = await db.Set<PaperlessImportCheckpoint>()
                .SingleAsync(c => c.JobId == prepared.JobId && c.DocumentId != null, Ct);
            checkpoint.State = PaperlessImportCheckpointState.Pending;
            checkpoint.DocumentId = null;
            await db.SaveChangesAsync(Ct);
        }

        var completed = await Importer(database, folder.Path, enricher)
            .ResumeAsync(prepared.JobId, source, Ct);

        Assert.True(completed.IsReconciled);
        Assert.Equal(2, enricher.Calls);
        Assert.Equal(2, completed.FiledDocuments);
    }

    [Fact]
    public async Task Ai_refresh_pauses_on_the_daily_limit_and_resumes_without_filing_stale_metadata()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var enricher = new SyntheticEnricher { Problem = "daily-limit" };
        var importer = Importer(database, folder.Path, enricher);
        var prepared = await importer.StartAsync(
            owner, SourceNamespace, source, PaperlessImportMode.AiMetadata, Ct);

        var paused = await importer.RunAsync(prepared.JobId, source, Ct);

        Assert.Equal(PaperlessImportJobState.Paused, paused.State);
        Assert.Equal(0, paused.FiledDocuments);
        Assert.Contains(paused.Checkpoints, checkpoint => checkpoint.Problem == "daily-limit");
        enricher.Problem = null;
        var completed = await importer.ResumeAsync(prepared.JobId, source, Ct);
        Assert.Equal(PaperlessImportJobState.Completed, completed.State);
        Assert.True(completed.IsReconciled);
        Assert.Equal(3, enricher.Calls);
    }

    [Fact]
    public async Task Exact_import_is_the_default_and_never_runs_enrichment()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var enricher = new SyntheticEnricher();
        var importer = Importer(database, folder.Path, enricher);

        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var completed = await importer.RunAsync(prepared.JobId, source, Ct);

        Assert.True(completed.IsReconciled);
        Assert.Equal(PaperlessImportMode.Exact, completed.Mode);
        Assert.Equal(0, enricher.Calls);
    }

    [Fact]
    public async Task A_prepared_import_refuses_a_different_mode()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var importer = Importer(database, folder.Path, new SyntheticEnricher());
        await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var restarted = Importer(database, folder.Path);
        Assert.Equal(PaperlessImportMode.Exact,
            (await restarted.GetAsync(owner, SourceNamespace, Ct))?.Mode);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            importer.StartAsync(owner, SourceNamespace, source, PaperlessImportMode.AiMetadata, Ct));
    }

    [Fact]
    public async Task Resuming_reconciles_reordered_source_metadata_after_an_interrupted_checkpoint()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithRelationships();
        var first = source.Paperless.Documents[0];
        first.Tags.Add(source.Paperless.AddLabel(source.Paperless.Tags, "Synthetic second tag").Id);
        first.Notes.AddRange(["Synthetic first note", "Synthetic second note"]);
        var importer = Importer(database, folder.Path);
        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        await importer.RunNextAsync(prepared.JobId, source, Ct);
        await using (var db = database.CreateDbContext())
        {
            var checkpoint = await db.Set<PaperlessImportCheckpoint>()
                .SingleAsync(c => c.JobId == prepared.JobId && c.DocumentId != null, Ct);
            checkpoint.State = PaperlessImportCheckpointState.Pending;
            checkpoint.DocumentId = null;
            await db.SaveChangesAsync(Ct);
        }
        first.Tags.Reverse();
        first.Notes.Reverse();
        var fields = first.Fields.Reverse().ToArray();
        first.Fields.Clear();
        foreach (var field in fields)
            first.Fields.Add(field.Key, field.Value);

        var beforeResume = source.ExportCalls;
        var completed = await Importer(database, folder.Path).ResumeAsync(prepared.JobId, source, Ct);

        Assert.True(completed.IsReconciled);
        Assert.Equal(2, completed.FiledDocuments);
        Assert.Equal(1, source.ExportCalls - beforeResume);
        await using var verify = database.CreateDbContext();
        Assert.Equal(2, await verify.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Continuous_run_validates_the_plan_once_for_multiple_checkpoints()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var importer = Importer(database, folder.Path);
        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var beforeRun = source.ExportCalls;

        var completed = await importer.RunAsync(prepared.JobId, source, Ct);

        Assert.True(completed.IsReconciled);
        Assert.Equal(1, source.ExportCalls - beforeRun);
    }

    [Fact]
    public async Task A_single_checkpoint_refuses_changed_source_metadata()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var importer = Importer(database, folder.Path);
        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        source.Paperless.Documents[0].Content = "Changed synthetic text";

        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.RunNextAsync(prepared.JobId, source, Ct));
        Assert.Equal(0, (await importer.GetAsync(prepared.JobId, Ct)).FiledDocuments);
    }

    [Fact]
    public async Task A_failed_source_read_retries_only_its_checkpoint_after_restart()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var importer = Importer(database, folder.Path);
        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var failingId = source.Paperless.Documents[1].Id;
        source.Failures.Add(failingId);

        await Assert.ThrowsAsync<IOException>(() => importer.RunAsync(prepared.JobId, source, Ct));
        var failed = await importer.GetAsync(prepared.JobId, Ct);
        Assert.Equal(PaperlessImportJobState.Failed, failed.State);
        Assert.Equal(1, failed.FiledDocuments);
        Assert.Equal(1, failed.FailedDocuments);
        Assert.Equal(1, failed.ExecutionIssues);
        Assert.Contains(failed.Checkpoints, checkpoint =>
            checkpoint.SourceItemId == failingId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            && checkpoint.Problem == "source-read-failed");

        source.Failures.Clear();
        var restarted = Importer(database, folder.Path);
        var completed = await restarted.RetryAsync(prepared.JobId, source, Ct);
        Assert.Equal(PaperlessImportJobState.Completed, completed.State);
        Assert.True(completed.IsReconciled);
        Assert.Equal(0, completed.ExecutionIssues);
        Assert.Equal(1, completed.Checkpoints[0].Attempts);
        Assert.Equal(2, completed.Checkpoints[1].Attempts);
        await using var verify = database.CreateDbContext();
        Assert.Equal(2, await verify.Documents.CountAsync(Ct));
        Assert.Empty(source.Paperless.Requests);
    }

    [Fact]
    public async Task Filing_retains_source_text_notes_and_unmapped_fields_without_page_attribution()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var first = source.Paperless.Documents[0];
        first.Content = "Synthetic source text";
        first.Notes.Add("Synthetic source note");
        var field = source.Paperless.AddField("Synthetic selection", "select");
        first.Fields[field.Id] = "synthetic selection";
        var importer = Importer(database, folder.Path);

        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var completed = await importer.RunAsync(prepared.JobId, source, Ct);

        Assert.True(completed.IsReconciled);
        await using var verify = database.CreateDbContext();
        var sourceId = first.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var filed = await verify.Documents.SingleAsync(d => d.SourceItemId == sourceId, Ct);
        var metadata = System.Text.Json.JsonSerializer.Deserialize<PaperlessDocument>(
            Assert.IsType<string>(filed.SourceMetadataJson));
        Assert.NotNull(metadata);
        Assert.Equal(first.Content, metadata.Content);
        Assert.Equal(first.Notes, metadata.Notes);
        Assert.Contains(metadata.CustomFields, value => value.Field == field.Id && value.Value != null
            && value.Value.ToString() == "synthetic selection");
        Assert.Empty(await verify.Set<DocumentPage>().Where(p => p.DocumentId == filed.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_cancelled_item_resumes_from_its_pending_checkpoint_in_a_new_runner()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var importer = Importer(database, folder.Path);
        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var interruptedId = source.Paperless.Documents[1].Id;
        source.Cancellations.Add(interruptedId);

        await Assert.ThrowsAsync<OperationCanceledException>(() => importer.RunAsync(prepared.JobId, source, Ct));
        var interrupted = await importer.GetAsync(prepared.JobId, Ct);
        Assert.Equal(PaperlessImportJobState.Running, interrupted.State);
        Assert.Equal(1, interrupted.FiledDocuments);
        Assert.Equal(1, interrupted.PendingDocuments);
        Assert.Equal(0, interrupted.FailedDocuments);

        source.Cancellations.Clear();
        var completed = await Importer(database, folder.Path).ResumeAsync(prepared.JobId, source, Ct);
        Assert.True(completed.IsReconciled);
        Assert.Equal(2, completed.FiledDocuments);
        Assert.Equal(1, completed.Checkpoints[0].Attempts);
        Assert.Equal(2, completed.Checkpoints[1].Attempts);
        await using var verify = database.CreateDbContext();
        Assert.Equal(2, await verify.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task An_original_with_a_different_hash_is_refused_before_filing()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var importer = Importer(database, folder.Path);
        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        source.ChangedOriginals[source.Paperless.Documents[0].Id] = "changed synthetic original"u8.ToArray();

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.RunAsync(prepared.JobId, source, Ct));
        var result = await importer.GetAsync(prepared.JobId, Ct);
        Assert.Equal(PaperlessImportJobState.Failed, result.State);
        Assert.Equal(0, result.FiledDocuments);
        Assert.Equal(1, result.FailedDocuments);
        Assert.Equal(0, result.VerifiedOriginalReferences);
        await using var verify = database.CreateDbContext();
        Assert.Empty(await verify.Documents.ToListAsync(Ct));
        Assert.False(Directory.Exists(Path.Combine(folder.Path, "originals")));
        Assert.Empty(source.Paperless.Requests);
    }

    [Fact]
    public async Task An_unresolved_source_relationship_stops_without_silently_omitting_it()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var paperless = new FakePaperless();
        var first = paperless.AddDocument("Synthetic first");
        var tag = paperless.AddLabel(paperless.Tags, "Synthetic tag");
        first.Tags.Add(tag.Id);
        first.Tags.Add(9999);
        var source = new SyntheticImportSource(paperless);
        var importer = Importer(database, folder.Path);

        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var result = await importer.RunNextAsync(prepared.JobId, source, Ct);
        Assert.Equal(PaperlessImportJobState.Failed, result.State);
        Assert.Equal(1, result.DryRunDiscrepancies);
        Assert.Equal(1, result.ExecutionIssues);
        Assert.False(result.IsReconciled);
        await using var verify = database.CreateDbContext();
        Assert.Empty(await verify.Documents.ToListAsync(Ct));
        Assert.Empty(source.Paperless.Requests);
    }

    [Fact]
    public async Task A_permanently_removed_source_is_not_refiled_and_is_counted_apart()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var source = SourceWithDocuments();
        var removed = source.Paperless.Documents[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await using (var db = database.CreateDbContext())
        {
            db.DeletedDocumentSources.Add(new DeletedDocumentSource
            {
                Source = SourceNamespace,
                SourceItemId = removed,
                SourcePart = 1,
                DeletedAt = TimeProvider.System.GetUtcNow(),
            });
            await db.SaveChangesAsync(Ct);
        }
        var importer = Importer(database, folder.Path);

        var prepared = await importer.StartAsync(owner, SourceNamespace, source, Ct);
        var result = await importer.ResumeAsync(prepared.JobId, source, Ct);

        Assert.Equal(PaperlessImportJobState.Completed, result.State);
        Assert.Equal(2, result.ExpectedDocuments);
        Assert.Equal(1, result.FiledDocuments);
        Assert.Equal(1, result.PermanentlyDeletedDocuments);
        Assert.Equal(0, result.FailedDocuments);
        Assert.Equal(0, result.PendingDocuments);
        Assert.False(result.IsReconciled);
        Assert.Equal(PaperlessImportCheckpointState.PermanentlyDeleted,
            result.Checkpoints.Single(c => c.SourceItemId == removed).State);
        await using var verify = database.CreateDbContext();
        Assert.DoesNotContain(await verify.Documents.ToListAsync(Ct), d => d.SourceItemId == removed);
        Assert.Single(await verify.Documents.ToListAsync(Ct));
    }

    static PaperlessImporter Importer(
        TestDatabase database, string root, IPaperlessImportEnricher? enricher = null)
    {
        var blobs = new ArchiveBlobStore(root);
        return new PaperlessImporter(
            database, new DocumentWriter(database, blobs, TimeProvider.System), TimeProvider.System, enricher);
    }

    static SyntheticImportSource SourceWithDocuments()
    {
        var paperless = new FakePaperless();
        paperless.AddDocument("Synthetic first").Original = "synthetic first original"u8.ToArray();
        paperless.AddDocument("Synthetic second").Original = "synthetic second original"u8.ToArray();
        return new(paperless);
    }

    static SyntheticImportSource SourceWithRelationships()
    {
        var source = SourceWithDocuments();
        var correspondent = source.Paperless.AddLabel(source.Paperless.Correspondents, "Synthetic correspondent");
        var type = source.Paperless.AddLabel(source.Paperless.DocumentTypes, "Synthetic type");
        var tag = source.Paperless.AddLabel(source.Paperless.Tags, "Synthetic tag");
        var field = source.Paperless.AddField("Synthetic source", "string");
        var link = source.Paperless.AddField("Synthetic links", "documentlink");
        var first = source.Paperless.Documents[0];
        var second = source.Paperless.Documents[1];
        first.Correspondent = correspondent.Id;
        first.DocumentType = type.Id;
        first.Tags.Add(tag.Id);
        first.Fields[field.Id] = "Synthetic mapped value";
        first.Fields[link.Id] = new System.Text.Json.Nodes.JsonArray(second.Id);
        return source;
    }

    static async Task<int> AddOwnerAsync(TestDatabase database)
    {
        await using var db = database.CreateDbContext();
        var owner = new Account
        {
            Username = "importer",
            NormalizedUsername = "IMPORTER",
            SecurityStamp = "synthetic",
        };
        db.Accounts.Add(owner);
        await db.SaveChangesAsync(Ct);
        return owner.Id;
    }

    sealed class SyntheticImportSource(FakePaperless paperless) : IPaperlessImportSource
    {
        public FakePaperless Paperless { get; } = paperless;
        public int ExportCalls { get; private set; }
        public HashSet<int> Failures { get; } = [];
        public HashSet<int> Cancellations { get; } = [];
        public Dictionary<int, byte[]> ChangedOriginals { get; } = [];

        public PaperlessCoverageSource Export()
        {
            ExportCalls++;
            return Paperless.Export();
        }

        public Task<PaperlessImportOriginal> OpenOriginalAsync(int sourceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failures.Contains(sourceId))
                throw new IOException("Synthetic source interruption.");
            if (Cancellations.Contains(sourceId))
                throw new OperationCanceledException("Synthetic process interruption.", cancellationToken);
            var bytes = ChangedOriginals.TryGetValue(sourceId, out var changed)
                ? changed
                : Paperless.Documents.Single(document => document.Id == sourceId).Original;
            return Task.FromResult(new PaperlessImportOriginal("application/pdf", new MemoryStream(bytes, writable: false)));
        }
    }

    sealed class SyntheticEnricher : IPaperlessImportEnricher
    {
        public int Calls { get; private set; }
        public string? Problem { get; set; }

        public Task<PaperlessImportEnrichment> EnrichAsync(
            PaperlessImportJob job,
            PaperlessImportPlan.DocumentEntry entry,
            PaperlessImportOriginal original,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (Problem is { } problem)
                return Task.FromResult(new PaperlessImportEnrichment { Problem = problem });
            return Task.FromResult(new PaperlessImportEnrichment
            {
                Title = "Kenny title " + entry.Source.ItemId,
                Summary = "Kenny summary",
                Date = new DateOnly(2026, 12, 24),
                Correspondent = "Kenny correspondent",
                DocumentType = "Kenny document type",
                Pages =
                [
                    new(1, 1, [new DocumentDetails.PageText(PageTextEngine.Tesseract, "Synthetic Kenny OCR")]),
                ],
                ArchivePdf = new MemoryStream("synthetic Kenny derivative"u8.ToArray(), writable: false),
            });
        }

        public void Complete(PaperlessImportPlan.DocumentEntry entry)
        {
        }
    }
}
