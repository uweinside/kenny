using System.Security.Cryptography;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.Core.Research;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Core.Transfer.V1;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Transfer;

/// <summary>
/// Checks an archive and restores it into a fresh Kenny. Files go in first: nothing refers to them, so nobody sees
/// them, and each is recorded as a pending removal, so an interrupted restore is always cleaned up. All rows follow in
/// one transaction, whose commit makes the whole collection visible at once. Kenny stays usable meanwhile; only the
/// final comparison and the commit exclude other work.
/// </summary>
internal sealed partial class InstanceRestorer(
    IDbContextFactory<KennyDb> databases,
    DatabaseLeaseAccessor leases,
    OperationGate gate,
    ArchiveBlobStore blobs,
    JobFolders folders,
    TransferFolder transfer,
    TrashCollector trash,
    SettingsStore settingsStore,
    ArchiveContextStore archiveContext,
    IOptionsMonitor<KennyOptions> options,
    AiTaskEmbeddings embeddings,
    DevPaperlessImport paperless,
    ResetNotifications notifications,
    TimeProvider time,
    ILogger<InstanceRestorer> logger)
{
    /// <summary>The row that says how the last restore ended. "running" after a start means that it was interrupted.</summary>
    internal const string MarkerKey = "instance-restore";

    const string Running = "running";
    const string Completed = "completed";
    const int RecordBatch = 5_000;
    static readonly TimeSpan s_cleanUpPatience = TimeSpan.FromMinutes(10);
    static readonly TimeSpan s_exclusivePatience = TimeSpan.FromMinutes(1);

    /// <summary>Reads the whole archive and describes it. Changes nothing.</summary>
    public async Task<ArchiveSummary> CheckAsync(string path, string username, Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        report(new(TransferPhase.Preparing));
        await using var reader = await ArchiveReader.OpenAsync(path, transfer.Limits, cancellationToken).ConfigureAwait(false);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // Checksums first: a flipped bit in a record must read as damage, not as a mistake in the archive.
        await reader.CheckFilesAsync((done, total) => report(new(TransferPhase.CheckingFiles, Bytes: done, TotalBytes: total)), cancellationToken).ConfigureAwait(false);
        var contents = await ReadAllAsync(reader, db, TransferPhase.CheckingRecords, report, cancellationToken).ConfigureAwait(false);
        foreach (var file in reader.Files.Where(f => f != ArchiveFormat.Readme && !DataFiles.All.Contains(f) && !IsRestored(f, contents)))
            reader.AddUnknown(file);

        var manifest = reader.Manifest;
        var here = (await db.Accounts.AsNoTracking().Select(a => a.NormalizedUsername).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        var accounts = contents.Accounts.Select(a => new ArchiveAccount(a.Username, here.Contains(AccountService.Normalize(a.Username)), a.IsAdmin)).ToList();
        var required = Required(reader);
        var blockers = await InstanceState.FindContentAsync(db, cancellationToken).ConfigureAwait(false);
        if (CountJobFolders(reader, contents) is > 0 and var foreign)
            blockers.Add(new(RestoreBlockerKind.JobFiles, foreign));
        if (MissingSpace(reader) is > 0 and var missing)
            blockers.Insert(0, new(RestoreBlockerKind.NotEnoughSpace, missing));
        return new ArchiveSummary
        {
            Fingerprint = reader.Fingerprint,
            ExportId = manifest.ExportId,
            CreatedAt = manifest.CreatedAt.ToUniversalTime(),
            // The release is enough for people; the manifest keeps the commit after the plus sign.
            KennyVersion = manifest.Source.Version.Split('+')[0] is { Length: <= 40 } version ? version : "",
            FormatVersion = manifest.FormatVersion,
            Documents = contents.Count<Document>(),
            TrashedDocuments = contents.TrashedDocuments,
            Pages = contents.Pages,
            Tags = contents.Count<DocumentTag>(),
            Correspondents = contents.Count<Correspondent>(),
            Jobs = contents.Count<Job>(),
            OpenJobs = contents.OpenJobs,
            Files = manifest.Originals.Files + manifest.Derivatives.Files + manifest.JobFiles.Files,
            Bytes = reader.Files.Sum(reader.Length),
            RequiredBytes = required,
            Accounts = accounts,
            Warnings = Warnings(reader, contents, accounts, username),
            Blockers = blockers,
        };
    }

    /// <summary>
    /// Restores the archive that <see cref="CheckAsync"/> described with <paramref name="fingerprint"/>. On any failure
    /// the caller runs <see cref="CleanUpAsync"/>.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(string path, string fingerprint, string username, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        report(new(TransferPhase.Preparing));
        await trash.RemoveLeftoversAsync(s_exclusivePatience, cancellationToken).ConfigureAwait(false);
        // Keeps a garbage collection and a reset away from the files that nothing refers to yet.
        var lease = await gate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var reader = await ArchiveReader.OpenAsync(path, transfer.Limits, cancellationToken).ConfigureAwait(false);
            if (reader.Fingerprint != fingerprint)
                throw new TransferException(TransferProblem.ArchiveChanged);

            ArchiveContents contents;
            // PostgreSQL keeps microseconds; the time identifies this restore's records, so it must survive the round trip.
            var started = DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds());
            await using (var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                contents = await ReadAllAsync(reader, db, TransferPhase.Preparing, _ => { }, cancellationToken).ConfigureAwait(false);
                await RequireFreshAsync(db, cancellationToken).ConfigureAwait(false);
                if (CountJobFolders(reader, contents) is > 0 and var foreign)
                    throw new TransferException(TransferProblem.NotEmpty, $"{RestoreBlockerKind.JobFiles}: {foreign}");
                if (MissingSpace(reader) > 0)
                    throw new TransferException(TransferProblem.NotEnoughSpace);
                await SaveMarkerAsync(db, new Marker(Running, started, null), username, cancellationToken).ConfigureAwait(false);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var (files, recorded) = await RestoreFilesAsync(reader, contents, started, report, cancellationToken).ConfigureAwait(false);
            var result = new RestoreResult(reader.Manifest.ExportId, default, contents.Count<Document>(), files, reader.Files.Sum(reader.Length));
            // Without its index the embeddings table stays locked until the commit. The background indexer reads it every
            // minute and would run into a timeout. Declared first, so the pause outlasts the transaction.
            using var pause = await RetryAsync(() => gate.PauseBackgroundAsync(TimeSpan.FromSeconds(10), time, cancellationToken), cancellationToken)
                .ConfigureAwait(false) ?? throw new TransferException(TransferProblem.Busy);
            await using (var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                db.ChangeTracker.AutoDetectChangesEnabled = false;
                // One batch can wait for a large vector index on a slow disk.
                db.Database.SetCommandTimeout(TimeSpan.FromHours(1));
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var (restored, preferences) = await RestoreRecordsAsync(db, reader, report, cancellationToken).ConfigureAwait(false);

                report(new(TransferPhase.Finishing));
                lease.Dispose();
                using var exclusive = await RetryAsync(() => gate.BeginMaintenanceAsync(TimeSpan.FromSeconds(10), time, cancellationToken), cancellationToken)
                    .ConfigureAwait(false) ?? throw new TransferException(TransferProblem.Busy);
                if (!await leases.Current.TryResetLockAsync(cancellationToken).ConfigureAwait(false))
                    throw new TransferException(TransferProblem.Busy);
                try
                {
                    // A garbage collection between the two locks would have removed a record together with its file.
                    if (await db.PendingRemovals.Where(r => r.Recorded == started).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) != recorded)
                        throw new TransferException(TransferProblem.ChangedMeanwhile);
                    await VerifyAsync(db, restored, cancellationToken).ConfigureAwait(false);
                    await AdvanceIdentitiesAsync(db, cancellationToken).ConfigureAwait(false);
                    await RestorePreferencesAsync(db, restored.Settings, preferences, cancellationToken).ConfigureAwait(false);
                    await AddMissingVocabularyAsync(db, cancellationToken).ConfigureAwait(false);
                    result = result with { Completed = time.GetUtcNow() };
                    await SaveMarkerAsync(db, new Marker(Completed, started, result), username, cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.DetectChanges();
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    await RefreshAsync().ConfigureAwait(false);
                }
                finally
                {
                    await leases.Current.ReleaseResetLockAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            LogRestored(result.Documents, result.Files, result.Bytes);
            await AnalyzeAsync().ConfigureAwait(false);
            return result;
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <summary>How the last restore ended: null for none, a result, or interrupted.</summary>
    public async Task<(bool Interrupted, RestoreResult? Result)> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var json = await db.Settings.AsNoTracking().Where(r => r.Key == MarkerKey).Select(r => r.Json)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var marker = json is null ? null : JsonSerializer.Deserialize<Marker>(json);
        return (marker?.State == Running, marker?.Result);
    }

    /// <summary>
    /// Removes the files of a restore that did not complete. It reads only what the database recorded, so it is safe to
    /// repeat, also after a commit whose confirmation got lost: then nothing is recorded any more.
    /// </summary>
    public async Task CleanUpAsync(CancellationToken cancellationToken)
    {
        if (!await trash.RemoveLeftoversAsync(s_cleanUpPatience, cancellationToken).ConfigureAwait(false))
            LogLeftovers();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Settings.FindAsync([MarkerKey], cancellationToken).ConfigureAwait(false) is { } row
            && JsonSerializer.Deserialize<Marker>(row.Json)?.State == Running)
        {
            db.Settings.Remove(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<ArchiveContents> ReadAllAsync(ArchiveReader reader, KennyDb db, TransferPhase phase, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        var contents = new ArchiveContents(reader, db.Model, embeddings.Model);
        await contents.ReadPeopleAsync(cancellationToken).ConfigureAwait(false);
        var total = reader.Manifest.Data.First(d => d.Path == DataFiles.Documents).Records;
        // The accounts here do not matter while checking, so each stands for itself.
        var accounts = contents.Accounts.ToDictionary(a => a.Id, a => a.Id);
        await foreach (var _ in contents.ReadAsync(accounts, done => report(new(phase, done, total)), cancellationToken).ConfigureAwait(false))
        {
        }
        return contents;
    }

    static bool IsRestored(string file, ArchiveContents contents) =>
        ArchiveFormat.TryBlob(file, out var original, out var sha256) ? contents.Blobs.Contains(new(original, Sha256Digest.Parse(sha256)))
        : ArchiveFormat.TryJobFile(file, out var jobId, out var name) && contents.HasJob(jobId) && JobFolders.IsJobFile(name);

    /// <summary>The files once more in the archive folder, and the records with their search indexes in the database.</summary>
    static long Required(ArchiveReader reader)
    {
        var data = reader.Manifest.Data.Sum(d => d.Bytes);
        return checked(reader.Files.Sum(reader.Length) - data + data * 4);
    }

    /// <summary>
    /// How many bytes are missing for a restore. The jobs can have a volume of their own; when they share one with the
    /// archive, the first comparison covers both.
    /// </summary>
    long MissingSpace(ArchiveReader reader)
    {
        long Missing(string folder, long bytes) => bytes == 0 ? 0 : bytes - (transfer.FreeSpace(folder) - TransferFolder.Reserve);
        var jobs = reader.Files.Where(f => f.StartsWith(ArchiveFormat.JobFiles, StringComparison.Ordinal)).Sum(reader.Length);
        return Math.Max(Missing(options.CurrentValue.Archive.Folder, Required(reader)), Missing(folders.Root, jobs));
    }

    List<ArchiveWarning> Warnings(ArchiveReader reader, ArchiveContents contents, List<ArchiveAccount> accounts, string username)
    {
        var warnings = new List<ArchiveWarning>();
        if (reader.Unknown.Count > 0)
            warnings.Add(new(ArchiveWarningKind.UnknownContent, string.Join(", ", reader.Unknown.Take(5)), reader.Unknown.Count));
        if (accounts.All(a => !string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase)))
            warnings.Add(new(ArchiveWarningKind.YouOwnNothing, username));
        if (accounts.Where(a => !a.ExistsHere).ToList() is { Count: > 0 } created)
        {
            warnings.Add(new(ArchiveWarningKind.AccountsNeedPassword, string.Join(", ", created.Select(a => a.Username)), created.Count));
            if (created.Where(a => a.WasAdmin).ToList() is { Count: > 0 } administrators)
                warnings.Add(new(ArchiveWarningKind.AdministratorsLoseRole, string.Join(", ", administrators.Select(a => a.Username)), administrators.Count));
        }
        if (contents.DocumentsToIndex > 0)
            warnings.Add(new(ArchiveWarningKind.EmbeddingsRebuilt, embeddings.Model, contents.DocumentsToIndex));
        foreach (var section in contents.Settings.Where(s => Accept(s) is null))
            warnings.Add(new(ArchiveWarningKind.SettingsNotAccepted, SectionKey(section)));
        if (contents.InterruptedJobs > 0)
            warnings.Add(new(ArchiveWarningKind.InterruptedJobs, Count: contents.InterruptedJobs));
        return warnings;
    }

    static async Task RequireFreshAsync(KennyDb db, CancellationToken cancellationToken)
    {
        if ((await InstanceState.FindContentAsync(db, cancellationToken).ConfigureAwait(false)).FirstOrDefault() is { } found)
            throw new TransferException(TransferProblem.NotEmpty, $"{found.Kind}: {found.Count}");
    }

    /// <summary>
    /// Counts the job folders of the archive that are already on the disk, for example because only the database was
    /// replaced. Restoring would mix the two and cleaning up would delete both. The same goes for what an earlier restore
    /// left and nobody could delete.
    /// </summary>
    int CountJobFolders(ArchiveReader reader, ArchiveContents contents) =>
        reader.Files.Where(f => IsRestored(f, contents)).Select(f => ArchiveFormat.TryJobFile(f, out var jobId, out _) ? jobId : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).Count(jobId => Directory.Exists(folders.PathOf(jobId)));

    async Task<(long Files, long Recorded)> RestoreFilesAsync(ArchiveReader reader, ArchiveContents contents, DateTimeOffset started,
        Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        // Two names with other extensions can stand for the same stored file.
        var files = reader.Files.Where(f => IsRestored(f, contents))
            .DistinctBy(f => ArchiveFormat.TryBlob(f, out var original, out var sha256) ? $"{original} {sha256}" : f, StringComparer.Ordinal).ToList();
        var recorded = await RecordAsync(files, started, cancellationToken).ConfigureAwait(false);
        // What is there already needs no flush above it.
        string[] existing = [Existing(folders.Root), Existing(blobs.Root)];
        folders.EnsureRoot();
        var total = files.Sum(reader.Length);
        long done = 0;
        foreach (var file in files)
        {
            if (ArchiveFormat.TryBlob(file, out var original, out var sha256))
                await reader.ReadFileAsync(file, input => blobs.StoreExpectedAsync(Kind(original), sha256, input, cancellationToken), cancellationToken).ConfigureAwait(false);
            else if (ArchiveFormat.TryJobFile(file, out var jobId, out var name))
                await reader.ReadFileAsync(file, input => folders.RestoreAsync(jobId, name, input, cancellationToken), cancellationToken).ConfigureAwait(false);
            done += reader.Length(file);
            report(new(TransferPhase.RestoringFiles, Bytes: done, TotalBytes: total));
        }
        // Everything must be on the disk before the commit makes it visible, but not one file after the other: by now the
        // system has written most of it, so this only waits for the rest.
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = ArchiveFormat.TryBlob(file, out var original, out var sha256) ? blobs.PathOf(Kind(original), sha256)
                : ArchiveFormat.TryJobFile(file, out var jobId, out var name) ? folders.PathOf(jobId, name)
                : throw new InvalidOperationException("Only stored files are restored.");
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
            RandomAccess.FlushToDisk(handle);
            for (var folder = Path.GetDirectoryName(path); folder is not null && written.Add(folder) && !existing.Contains(folder); folder = Path.GetDirectoryName(folder))
            {
            }
        }
        foreach (var folder in written)
            DirectoryFlush.Flush(folder);
        return (files.Count, recorded);
    }

    static string Existing(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is { } parent)
            folder = parent;
        return folder;
    }

    static DocumentAssetKind Kind(bool original) => original ? DocumentAssetKind.Original : DocumentAssetKind.ArchivePdf;

    /// <summary>
    /// Records every file and job folder before it is written. A stored file that is already here for another reason is
    /// left out, so cleaning up never deletes something this restore did not bring.
    /// </summary>
    async Task<long> RecordAsync(List<string> files, DateTimeOffset started, CancellationToken cancellationToken)
    {
        long recorded = 0;
        var jobs = new HashSet<string>(StringComparer.Ordinal);
        var batches = new Dictionary<PendingRemovalKind, List<string>>();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        async Task AddAsync(PendingRemovalKind kind, string key)
        {
            if (!batches.TryGetValue(kind, out var batch))
                batches[kind] = batch = [];
            batch.Add(key);
            if (batch.Count == RecordBatch)
                await FlushAsync(kind, batch).ConfigureAwait(false);
        }
        async Task FlushAsync(PendingRemovalKind kind, List<string> batch)
        {
            var name = kind.ToString();
            var keys = batch.ToArray();
            batch.Clear();
            recorded += await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pending_removals (kind, "key", recorded)
                SELECT {name}, key, {started} FROM unnest({keys}) AS key
                ON CONFLICT (kind, "key") DO UPDATE SET recorded = EXCLUDED.recorded
                """, cancellationToken).ConfigureAwait(false);
        }

        foreach (var file in files)
        {
            if (ArchiveFormat.TryBlob(file, out var original, out var sha256))
            {
                if (!blobs.Exists(Kind(original), sha256))
                    await AddAsync(original ? PendingRemovalKind.Original : PendingRemovalKind.Derivative, sha256).ConfigureAwait(false);
            }
            else if (ArchiveFormat.TryJobFile(file, out var jobId, out _) && jobs.Add(jobId))
                await AddAsync(PendingRemovalKind.JobFolder, jobId).ConfigureAwait(false);
        }
        foreach (var (kind, batch) in batches)
            if (batch.Count > 0)
                await FlushAsync(kind, batch).ConfigureAwait(false);
        return recorded;
    }

    /// <summary>
    /// Inserts what a fresh Kenny does not have. This takes minutes, in which people sign in and look around; whatever
    /// they would write to as well is left for <see cref="RestorePreferencesAsync"/>, or they would wait for this.
    /// </summary>
    async Task<(ArchiveContents Contents, Preferences Preferences)> RestoreRecordsAsync(KennyDb db, ArchiveReader reader,
        Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        // A tag saved between the check and the deletion would be lost. This mode also waits for an edit that so far only
        // locked its row; with a weaker one, the edit and the deletion would wait for each other. Reading goes on.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE document_tags IN EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
        await RequireFreshAsync(db, cancellationToken).ConfigureAwait(false);
        // What a fresh Kenny starts with gives way to the archive's own vocabulary.
        await db.Set<DocumentTag>().ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.Set<DocumentType>().ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.Set<DocumentField>().ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.MaintenanceSessions.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        var contents = new ArchiveContents(reader, db.Model, embeddings.Model);
        await contents.ReadPeopleAsync(cancellationToken).ConfigureAwait(false);
        var accounts = await RestoreAccountsAsync(db, contents.Accounts, cancellationToken).ConfigureAwait(false);
        var workspaces = new List<ResearchWorkspace>();

        var total = reader.Manifest.Data.First(d => d.Path == DataFiles.Documents).Records;
        var batch = new List<object>();
        long bytes = 0;
        string? vectorIndex = null;
        await foreach (var row in contents.ReadAsync(accounts, done => report(new(TransferPhase.RestoringRecords, done, total)), cancellationToken).ConfigureAwait(false))
        {
            if (row is ResearchWorkspace workspace)
            {
                workspaces.Add(workspace);
                continue;
            }
            if (batch.Count > 0 && (batch[0].GetType() != row.GetType() || batch.Count >= BatchSize(row) || bytes + contents.RowBytes > BatchBytes))
            {
                await SaveAsync(db, batch, cancellationToken).ConfigureAwait(false);
                bytes = 0;
            }
            if (row is DocumentEmbedding && vectorIndex is null)
                vectorIndex = await DropVectorIndexAsync(db, cancellationToken).ConfigureAwait(false);
            batch.Add(row);
            bytes += contents.RowBytes;
        }
        await SaveAsync(db, batch, cancellationToken).ConfigureAwait(false);
        if (vectorIndex is not null)
            await CreateVectorIndexAsync(db, vectorIndex, cancellationToken).ConfigureAwait(false);
        return (contents, new(contents.Accounts, accounts, workspaces));
    }

    /// <summary>What people change while they use Kenny; restored at the end, when nobody does.</summary>
    sealed record Preferences(IReadOnlyList<AccountRecord> Accounts, Dictionary<int, int> AccountIds, List<ResearchWorkspace> Workspaces);

    async Task RestorePreferencesAsync(KennyDb db, IReadOnlyList<SettingsRecord> settings, Preferences preferences, CancellationToken cancellationToken)
    {
        await db.Settings.Where(r => r.Key == TagStore.ContextTagsKey).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await RestoreSettingsAsync(db, settings, cancellationToken).ConfigureAwait(false);
        foreach (var account in preferences.Accounts)
        {
            var id = preferences.AccountIds[account.Id];
            await db.Accounts.Where(a => a.Id == id).ExecuteUpdateAsync(a => a.SetProperty(x => x.LastScanner, account.LastScanner)
                .SetProperty(x => x.LastPreset, account.LastPreset), cancellationToken).ConfigureAwait(false);
        }
        await db.ResearchWorkspaces.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await SaveAsync(db, [.. preferences.Workspaces], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the vector index away until all vectors are in. Building it once is several times faster than adding them to
    /// it one by one. Returns the definition to restore.
    /// </summary>
    static async Task<string> DropVectorIndexAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var definition = await db.Database.SqlQuery<string>($"""
            SELECT indexdef AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND indexname = 'ix_document_embeddings_vector'
            """).SingleAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("DROP INDEX ix_document_embeddings_vector", cancellationToken).ConfigureAwait(false);
        return definition;
    }

    /// <summary>
    /// Builds the index with enough memory to be fast, but in one process: parallel workers would need as much again in
    /// the container's small shared memory. The settings end with the transaction.
    /// </summary>
    static async Task CreateVectorIndexAsync(KennyDb db, string definition, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            "SET LOCAL maintenance_work_mem = '256MB'; SET LOCAL max_parallel_maintenance_workers = 0", cancellationToken).ConfigureAwait(false);
        // PostgreSQL's own description of the index, read above.
        await db.Database.ExecuteSqlRawAsync(definition, cancellationToken).ConfigureAwait(false);
    }

    // One row can be large. The rows of a batch are in memory more than once until they are stored.
    const long BatchBytes = 16 * 1024 * 1024;

    static int BatchSize(object row) => row switch
    {
        Document or MaintenanceSession => 50,
        DocumentEmbedding => 100,
        DocumentPageText => 200,
        _ => 1_000,
    };

    static async Task SaveAsync(KennyDb db, List<object> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
            return;
        // Documents point at tags and fields that are stored already; without this EF would insert them again.
        foreach (var document in batch.OfType<Document>())
        {
            foreach (var known in document.Tags.Cast<object>().Concat(document.Fields.Select(f => f.Field)).Where(e => db.Entry(e).State == EntityState.Detached))
                db.Attach(known);
        }
        db.AddRange(batch);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        batch.Clear();
    }

    /// <summary>
    /// Matches people by username. An account that is already here keeps its password, role and state. Others are created
    /// without a usable password or the administrator role, so the archive grants nobody access.
    /// </summary>
    async Task<Dictionary<int, int>> RestoreAccountsAsync(KennyDb db, IReadOnlyList<AccountRecord> records, CancellationToken cancellationToken)
    {
        var here = await db.Accounts.ToDictionaryAsync(a => a.NormalizedUsername, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var accounts = new List<(int Id, Account Account)>();
        var hasher = new PasswordHasher<Account>();
        foreach (var record in records)
        {
            var normalized = AccountService.Normalize(record.Username);
            if (!here.TryGetValue(normalized, out var account))
            {
                account = new Account
                {
                    Username = record.Username,
                    NormalizedUsername = normalized,
                    DisplayName = record.DisplayName,
                    Language = UiLanguage.IsSupported(record.Language) ? record.Language : UiLanguage.English,
                    IsAdmin = false,
                    Disabled = record.Disabled,
                    SecurityStamp = AccountService.NewStamp(),
                    Created = record.Created.ToUniversalTime(),
                    Changed = time.GetUtcNow(),
                    LastSignIn = record.LastSignIn?.ToUniversalTime(),
                };
                account.PasswordHash = hasher.HashPassword(account, RandomNumberGenerator.GetHexString(64));
                db.Accounts.Add(account);
            }
            accounts.Add((record.Id, account));
        }
        db.ChangeTracker.DetectChanges();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var ids = accounts.ToDictionary(a => a.Id, a => a.Account.Id);
        db.ChangeTracker.Clear();
        return ids;
    }

    async Task RestoreSettingsAsync(KennyDb db, IReadOnlyList<SettingsRecord> sections, CancellationToken cancellationToken)
    {
        foreach (var section in sections)
        {
            if (Accept(section) is not { } json)
                continue;
            var key = SectionKey(section);
            var row = await db.Settings.FindAsync([key], cancellationToken).ConfigureAwait(false);
            if (row is null)
                db.Settings.Add(row = new SettingRow { Key = key, Json = json, ChangedBy = section.ChangedBy });
            row.Json = json;
            row.ChangedBy = section.ChangedBy;
            row.Changed = section.Changed.ToUniversalTime();
        }
        db.ChangeTracker.DetectChanges();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    static string SectionKey(SettingsRecord section) => section.General is not null ? SettingsStore.GeneralKey
        : section.Scanners is not null ? SettingsStore.ScannersKey
        : section.ContextTagsAdded is not null ? TagStore.ContextTagsKey : ArchiveContextStore.Key;

    /// <summary>The stored form of a section, or null when Kenny could not run with it.</summary>
    string? Accept(SettingsRecord section)
    {
        var candidate = SettingsEditor.Clone(options.CurrentValue);
        if (section.General is { } general)
        {
            var settings = new GeneralSettings
            {
                DateFormat = general.DateFormat,
                TimeFormat = general.TimeFormat,
                DailyLimitUsd = general.DailyLimitUsd,
                RetentionDays = general.RetentionDays,
                SessionDays = general.SessionDays,
            };
            settings.ApplyTo(candidate);
            return KennyOptionsValidator.Check(candidate).Count == 0 ? SettingsStore.Write(settings) : null;
        }
        if (section.Scanners is { } scanners)
        {
            candidate.Scanners.Clear();
            foreach (var scanner in scanners)
                candidate.Scanners.Add(new ScannerOptions { Name = scanner.Name, Url = scanner.Url, EsclRoot = scanner.EsclRoot });
            return KennyOptionsValidator.Check(candidate).Count == 0 ? SettingsStore.Write([.. candidate.Scanners]) : null;
        }
        if (section.ContextTagsAdded is not null)
            return "{}";
        try
        {
            var json = section.ArchiveContext!.Value.GetRawText(); // One of the four is set; ArchiveContents checked it.
            ArchiveContext.Parse(json);
            return json;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Restored rows bring their IDs; new ones must continue after them. Never goes back, because someone may have taken a
    /// number since. Unlike <c>setval</c>, RESTART is undone with the transaction.
    /// </summary>
    static async Task AdvanceIdentitiesAsync(KennyDb db, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlRawAsync("""
            DO $$
            DECLARE c record; next bigint;
            BEGIN
                FOR c IN SELECT table_name, column_name, pg_get_serial_sequence(quote_ident(table_name), column_name) AS sequence
                         FROM information_schema.columns
                         WHERE table_schema = current_schema() AND is_identity = 'YES'
                LOOP
                    EXECUTE format('SELECT greatest((SELECT max(%I) + 1 FROM %I), (SELECT last_value + is_called::int FROM %s))',
                        c.column_name, c.table_name, c.sequence) INTO next;
                    EXECUTE format('ALTER SEQUENCE %s RESTART WITH %s', c.sequence, next);
                END LOOP;
            END $$;
            """, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Compares the row counts with the archive. This transaction sees its own rows and what others committed, so a scan
    /// or upload that arrived meanwhile shows up here; the restore then gives way instead of mixing the two.
    /// </summary>
    static async Task VerifyAsync(KennyDb db, ArchiveContents restored, CancellationToken cancellationToken)
    {
        async Task CompareAsync<T>() where T : class
        {
            if (await db.Set<T>().LongCountAsync(cancellationToken).ConfigureAwait(false) != restored.Count<T>())
                throw new TransferException(TransferProblem.ChangedMeanwhile, typeof(T).Name);
        }

        await CompareAsync<Document>().ConfigureAwait(false);
        await CompareAsync<DocumentPageText>().ConfigureAwait(false);
        await CompareAsync<DocumentEmbedding>().ConfigureAwait(false);
        await CompareAsync<Job>().ConfigureAwait(false);
        await CompareAsync<Correspondent>().ConfigureAwait(false);
        await CompareAsync<DocumentTag>().ConfigureAwait(false);
        await CompareAsync<DocumentType>().ConfigureAwait(false);
        await CompareAsync<DocumentField>().ConfigureAwait(false);
        await CompareAsync<DeletedDocumentSource>().ConfigureAwait(false);
        await CompareAsync<CorrectionRule>().ConfigureAwait(false);
        await CompareAsync<PaperlessImportJob>().ConfigureAwait(false);
        await CompareAsync<PaperlessImportCheckpoint>().ConfigureAwait(false);
        await CompareAsync<AiTaskRun>().ConfigureAwait(false);
        await CompareAsync<Cost>().ConfigureAwait(false);
    }

    /// <summary>An older archive can lack a document type or field that this Kenny's context already uses.</summary>
    static async Task AddMissingVocabularyAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var context = await db.Settings.AsNoTracking().Where(r => r.Key == ArchiveContextStore.Key).Select(r => r.Json)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (context is not null)
            await ArchiveContextStore.AddMissingVocabularyAsync(db, ArchiveContext.Parse(context), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tries for a while, because requests and page events come and go. An upload or a scan keeps Kenny busy longer.</summary>
    async Task<IDisposable?> RetryAsync(Func<ValueTask<IDisposable?>> enter, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            if (await enter().ConfigureAwait(false) is { } entered)
                return entered;
            if (time.GetElapsedTime(started) > s_exclusivePatience)
                return null;
            await Task.Delay(TimeSpan.FromMilliseconds(50), time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes the restored settings effective and tells the open pages. The commit is done, so whatever fails here must not
    /// turn a successful restore into a failed one.
    /// </summary>
    internal async Task RefreshAsync()
    {
        try
        {
            paperless.ForgetStatus();
            await settingsStore.ReloadAfterResetAsync(CancellationToken.None).ConfigureAwait(false);
            await archiveContext.ReloadAfterRestoreAsync(CancellationToken.None).ConfigureAwait(false);
            notifications.NotifyCompleted(null);
        }
        catch (Exception exception)
        {
            LogRefreshFailed(exception.GetType().Name);
        }
    }

    /// <summary>Gives the planner statistics for the new rows, so that the first searches are already fast.</summary>
    async Task AnalyzeAsync()
    {
        try
        {
            await using var db = await databases.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
            await db.Database.ExecuteSqlRawAsync("ANALYZE", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or InvalidOperationException)
        {
            LogRefreshFailed(exception.GetType().Name);
        }
    }

    async Task SaveMarkerAsync(KennyDb db, Marker marker, string username, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(marker);
        var row = await db.Settings.FindAsync([MarkerKey], cancellationToken).ConfigureAwait(false);
        if (row is null)
            db.Settings.Add(row = new SettingRow { Key = MarkerKey, Json = json, ChangedBy = username });
        row.Json = json;
        row.ChangedBy = username;
        row.Changed = time.GetUtcNow();
    }

    sealed record Marker(string State, DateTimeOffset Started, RestoreResult? Result);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive restored: {Documents} documents, {Files} files, {Bytes} bytes")]
    partial void LogRestored(long documents, long files, long bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Some files of an unfinished restore remain; the next garbage collection or restore removes them")]
    partial void LogLeftovers();

    [LoggerMessage(Level = LogLevel.Error, Message = "The restore is complete, but Kenny could not refresh itself ({ErrorType}); restart it")]
    partial void LogRefreshFailed(string errorType);
}
