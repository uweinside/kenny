using System.Data;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Core.Transfer.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Transfer;

/// <summary>
/// Writes everything worth keeping into one portable archive while Kenny keeps working.
/// All rows come from one repeatable-read snapshot. The files they name are immutable, and the caller holds the
/// operation gate, so no garbage collection or reset can remove one. Only the files of open jobs can change; they are
/// copied aside right after the snapshot starts, and the snapshot is taken again if one of these jobs moved meanwhile.
/// </summary>
internal sealed partial class InstanceExporter(
    IDbContextFactory<KennyDb> databases,
    ArchiveBlobStore blobs,
    JobFolders folders,
    TransferFolder transfer,
    TimeProvider time,
    ILogger<InstanceExporter> logger)
{
    const int DocumentBatch = 200;
    const int SnapshotAttempts = 8;
    const int CopyBuffer = 128 * 1024;

    static readonly string[] s_excluded =
    [
        "Passwords and sessions: people sign in again after an administrator sets a new password.",
        "Administrator rights of the exported accounts: they are recorded, but a restore does not grant them.",
        "API keys, tokens, the database password and sign-in keys: they belong to one installation.",
        "Configuration files, folder paths and values that were never changed in Settings.",
        "Search indexes and thumbnails: Kenny rebuilds them locally.",
        "Discovered scanner capabilities: checking a scanner again in Settings finds them.",
        "The daily spending floor kept after a data reset, unfinished file removals and temporary import files.",
        "Logs.",
    ];

    /// <summary>Writes the archive to <paramref name="path"/>. On any failure the caller deletes that file.</summary>
    public async Task<Manifest> ExportAsync(string path, Guid exportId, DateTimeOffset created, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        report(new(TransferPhase.Preparing));
        var work = transfer.Work;
        await using var db = await OpenSnapshotAsync(work, cancellationToken).ConfigureAwait(false);

        var files = await FindBlobsAsync(db, cancellationToken).ConfigureAwait(false);
        var doneJobs = await db.Jobs.Where(j => j.State == JobState.Done).OrderBy(j => j.Id).Select(j => j.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var fileBytes = await MeasureAsync(db, files, doneJobs, work, cancellationToken).ConfigureAwait(false);
        var databaseBytes = await db.Database.SqlQueryRaw<long>("SELECT pg_database_size(current_database()) AS \"Value\"")
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        transfer.RequireSpace(transfer.Exports, fileBytes + databaseBytes);

        await using var writer = await ArchiveWriter.CreateAsync(path, created, cancellationToken).ConfigureAwait(false);
        await writer.WriteFileAsync(ArchiveFormat.Readme, CompressionLevel.Optimal,
            output => output.WriteAsync(Encoding.UTF8.GetBytes(Readme.Text), cancellationToken).AsTask(), cancellationToken).ConfigureAwait(false);

        var models = new Dictionary<(string Model, int Dimensions), long>();
        var data = await WriteDataAsync(db, writer, files, models, work, report, cancellationToken).ConfigureAwait(false);
        // Nothing below reads the database, so a long copy does not hold back vacuum.
        await db.Database.RollbackTransactionAsync(cancellationToken).ConfigureAwait(false);

        var progress = new FileProgress(report, fileBytes);
        var (originals, derivatives) = await WriteBlobsAsync(writer, files, progress, cancellationToken).ConfigureAwait(false);
        var jobFiles = await WriteJobFilesAsync(writer, doneJobs, work, progress, cancellationToken).ConfigureAwait(false);

        report(new(TransferPhase.Finishing));
        Manifest? manifest = null;
        await writer.CompleteAsync(checksums => manifest = new Manifest
        {
            Format = ArchiveFormat.Name,
            FormatVersion = ArchiveFormat.CurrentVersion,
            ExportId = exportId,
            CreatedAt = created,
            Source = new SourceApplication { Name = "Kenny", Version = KennyVersion.Current },
            Compatibility = new ArchiveCompatibility { MinimumReaderVersion = 1, RequiredCapabilities = [] },
            Encrypted = false,
            Data = data,
            Originals = originals,
            Derivatives = derivatives,
            JobFiles = jobFiles,
            EmbeddingModels = [.. models.OrderBy(m => m.Key.Model, StringComparer.Ordinal).ThenBy(m => m.Key.Dimensions)
                .Select(m => new EmbeddingModel { Model = m.Key.Model, Dimensions = m.Key.Dimensions, Records = m.Value })],
            Checksums = checksums,
            Excluded = s_excluded,
        }, cancellationToken).ConfigureAwait(false);
        return manifest!; // CompleteAsync has called the function above.
    }

    async Task<KennyDb> OpenSnapshotAsync(string work, CancellationToken cancellationToken)
    {
        string? incomplete = null;
        for (var attempt = 1; attempt <= SnapshotAttempts; attempt++)
        {
            var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var coherent = false;
            try
            {
                db.Database.SetCommandTimeout(TimeSpan.FromHours(1));
                await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
                // The first query fixes what every later one sees.
                var open = await db.Jobs.AsNoTracking().Where(j => j.State != JobState.Done && j.State != JobState.Cancelled)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                var unchanged = await CopyOpenJobsAsync(open, work, cancellationToken).ConfigureAwait(false);
                // Files and row change one after the other, so only a job that stays like this has lost something.
                incomplete = unchanged ? await FindIncompleteAsync(open, work, cancellationToken).ConfigureAwait(false) : null;
                coherent = unchanged && incomplete is null;
                if (coherent)
                    return db;
            }
            finally
            {
                if (!coherent)
                    await db.DisposeAsync().ConfigureAwait(false);
            }
            LogSnapshotRetried(attempt);
            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), time, cancellationToken).ConfigureAwait(false);
        }
        throw incomplete is null ? new TransferException(TransferProblem.JobsKeepChanging)
            : new TransferException(TransferProblem.SourceFileDamaged, $"jobs/{incomplete}");
    }

    /// <summary>A job whose copy lacks a scanned page or the intact uploaded PDF. Kenny can make everything else again.</summary>
    static async Task<string?> FindIncompleteAsync(List<Job> open, string work, CancellationToken cancellationToken)
    {
        // The pages of a running scan are still arriving. All other open jobs have theirs, also while they are processed.
        foreach (var job in open.Where(j => !j.Scanning))
        {
            var copy = Path.Combine(work, job.Id);
            if ((Directory.Exists(copy) ? Directory.EnumerateFiles(copy, "page-*").Count() : 0) < job.Pages)
                return job.Id;
            if (job.Source != JobSource.Pdf)
                continue;
            var upload = Path.Combine(copy, JobFolders.OriginalPdf);
            if (!File.Exists(upload))
                return job.Id;
            await using var file = ArchiveBlobStore.ReadFile(upload);
            if (job.OriginalSha256 is { } sha256 && Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false)) != sha256)
                return job.Id;
        }
        return null;
    }

    /// <summary>
    /// Copies the files of open jobs and returns whether they still match their rows. Each file is replaced atomically,
    /// so a job in review needs only an unchanged row. A job that is still being scanned or processed is restored as
    /// interrupted and starts over from its captured pages, so for that one it is enough that nobody discarded it.
    /// </summary>
    async Task<bool> CopyOpenJobsAsync(List<Job> open, string work, CancellationToken cancellationToken)
    {
        transfer.EmptyWork();
        try
        {
            var files = open.SelectMany(job => folders.Files(job.Id).Select(name => (job.Id, Name: name, Path: folders.PathOf(job.Id, name)))).ToList();
            transfer.RequireSpace(work, files.Sum(f => new FileInfo(f.Path).Length));
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(work, file.Id, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); // The target is below the work folder.
                File.Copy(file.Path, target);
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        var ids = open.Select(j => j.Id).ToArray();
        await using var now = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // A job deletes files while it holds its row, before the change is visible. The shared lock waits for that.
        var current = await now.Jobs.FromSql($"SELECT * FROM jobs WHERE id = ANY({ids}) FOR SHARE").AsNoTracking()
            .Select(j => new { j.Id, j.State, j.Updated }).ToDictionaryAsync(j => j.Id, cancellationToken).ConfigureAwait(false);
        return open.All(job => current.TryGetValue(job.Id, out var row)
            && (InFlight(job) ? row.State != JobState.Cancelled : row.State == job.State && row.Updated == job.Updated));
    }

    static bool InFlight(Job job) => job.Scanning || job.State == JobState.Processing;

    /// <summary>Every stored file that a document or an upload refers to, with the extension it gets in the archive.</summary>
    static async Task<Dictionary<ArchiveBlob, string>> FindBlobsAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var files = new Dictionary<ArchiveBlob, string>();
        // Equal bytes can carry two media types; the smaller one names the file, whatever the order of the rows.
        var assets = db.Set<DocumentAsset>().GroupBy(a => new { Original = a.Kind == DocumentAssetKind.Original, a.Sha256 })
            .Select(g => new { g.Key.Original, g.Key.Sha256, MediaType = g.Min(a => a.MediaType) })
            .OrderBy(a => a.Original).ThenBy(a => a.Sha256);
        await foreach (var asset in assets.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            files.Add(new(asset.Original, Sha256Digest.Parse(asset.Sha256)), ArchiveFormat.Extension(asset.MediaType!)); // A group is never empty.
        var uploads = db.Jobs.Where(j => j.OriginalSha256 != null).Select(j => j.OriginalSha256!).Distinct().Order();
        await foreach (var sha256 in uploads.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            files.TryAdd(new(DocumentAssetKind.Original, sha256), ".pdf");
        return files;
    }

    /// <summary>Adds up the files to copy. A missing one is reported now, not after hours of copying.</summary>
    async Task<long> MeasureAsync(KennyDb db, Dictionary<ArchiveBlob, string> files, List<string> doneJobs, string work,
        CancellationToken cancellationToken)
    {
        long bytes = 0;
        foreach (var blob in files.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var file = blobs.OpenUnverified(blob.Kind, blob.Digest.ToString());
                bytes += file.Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new TransferException(TransferProblem.SourceFileDamaged, await OwnerAsync(db, blob, cancellationToken).ConfigureAwait(false), exception);
            }
        }
        foreach (var jobId in doneJobs)
            bytes += folders.Files(jobId).Sum(name => new FileInfo(folders.PathOf(jobId, name)).Length);
        return bytes + new DirectoryInfo(work).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
    }

    static async Task<string> OwnerAsync(KennyDb db, ArchiveBlob blob, CancellationToken cancellationToken)
    {
        var sha256 = blob.Digest.ToString();
        var document = await db.Set<DocumentAsset>().Where(a => a.Sha256 == sha256).OrderBy(a => a.DocumentId).Select(a => (Guid?)a.DocumentId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (document is { } id)
            return $"archive/{id}";
        var job = await db.Jobs.Where(j => j.OriginalSha256 == sha256).OrderBy(j => j.Id).Select(j => j.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return $"jobs/{job}";
    }

    static async Task<List<DataFile>> WriteDataAsync(KennyDb db, ArchiveWriter writer, Dictionary<ArchiveBlob, string> files,
        Dictionary<(string, int), long> models, string work, Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        var data = new List<DataFile>();
        async Task WriteAsync<T>(string path, IAsyncEnumerable<T> records, CompressionLevel compression = CompressionLevel.Optimal) =>
            data.Add(await writer.WriteRecordsAsync(path, records, compression, cancellationToken).ConfigureAwait(false));
        string PathOf(ArchiveBlob blob) => blob.PathWith(files[blob]);
        IAsyncEnumerable<TRecord> Rows<TEntity, TRecord>(IQueryable<TEntity> query, Func<TEntity, TRecord> map) where TEntity : class =>
            Map(query, map, cancellationToken);

        await WriteAsync(DataFiles.Accounts, Rows(db.Accounts.OrderBy(a => a.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.Settings, SettingsAsync(db, cancellationToken)).ConfigureAwait(false);
        await WriteAsync(DataFiles.Correspondents, Rows(db.Set<Correspondent>().OrderBy(c => c.Id),
            c => new NameRecord { Id = c.Id, Name = c.Name })).ConfigureAwait(false);
        await WriteAsync(DataFiles.DocumentTypes, Rows(db.Set<DocumentType>().OrderBy(t => t.Id),
            t => new NameRecord { Id = t.Id, Name = t.Name })).ConfigureAwait(false);
        await WriteAsync(DataFiles.Fields, Rows(db.Set<DocumentField>().OrderBy(f => f.Id),
            f => new FieldRecord { Id = f.Id, Name = f.Name, Kind = f.Kind })).ConfigureAwait(false);
        await WriteAsync(DataFiles.Tags, Rows(db.Set<DocumentTag>().Include(t => t.Subjects).OrderBy(t => t.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.Jobs, Rows(db.Jobs.OrderBy(j => j.Id), job =>
        {
            // The page count of a running scan can be behind the pages that were copied.
            if (job.Scanning)
                job.Pages = Directory.Exists(Path.Combine(work, job.Id)) ? Directory.EnumerateFiles(Path.Combine(work, job.Id), "page-*").Count() : 0;
            return RecordMapping.ToRecord(job, job.OriginalSha256 is { } sha256 ? PathOf(new(DocumentAssetKind.Original, sha256)) : null);
        })).ConfigureAwait(false);

        var total = await db.Documents.LongCountAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(DataFiles.Documents, DocumentsAsync(db, a => PathOf(new(a.Kind, a.Sha256)),
            done => report(new(TransferPhase.WritingRecords, done, total)), cancellationToken)).ConfigureAwait(false);
        await WriteAsync(DataFiles.PageTexts, PageTextsAsync(db)).ConfigureAwait(false);
        await WriteAsync(DataFiles.DeletedSources, Rows(db.DeletedDocumentSources.OrderBy(s => s.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.CorrectionRules, Rows(db.CorrectionRules.OrderBy(r => r.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.PaperlessImports, Rows(db.PaperlessImportJobs.OrderBy(j => j.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.PaperlessImportItems, Rows(db.Set<PaperlessImportCheckpoint>()
            .OrderBy(c => c.JobId).ThenBy(c => c.SourceItemId).ThenBy(c => c.SourcePart), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.PaperlessImportIssues, Rows(db.Set<PaperlessImportIssueRow>()
            .OrderBy(i => i.JobId).ThenBy(i => i.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.AiTasks, Rows(db.AiTaskRuns.Include(r => r.Checks).OrderBy(r => r.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.Costs, Rows(db.Costs.OrderBy(c => c.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.ResearchWorkspaces, Rows(db.ResearchWorkspaces.OrderBy(w => w.AccountId), RecordMapping.ToRecord)).ConfigureAwait(false);
        await WriteAsync(DataFiles.MaintenanceSessions, Rows(db.MaintenanceSessions.Include(s => s.Items).ThenInclude(i => i.Changes)
            .OrderBy(s => s.Id), RecordMapping.ToRecord)).ConfigureAwait(false);
        // Vectors hardly compress; the least effort already undoes the Base64 overhead.
        await WriteAsync(DataFiles.Embeddings, Rows(db.DocumentEmbeddings.OrderBy(e => e.DocumentId).ThenBy(e => e.Model).ThenBy(e => e.SourceId), embedding =>
        {
            var key = (embedding.Model, embedding.Vector.Memory.Length);
            models[key] = models.GetValueOrDefault(key) + 1;
            return RecordMapping.ToRecord(embedding);
        }), CompressionLevel.Fastest).ConfigureAwait(false);
        return data;
    }

    // Rows stream from the server one by one; nothing collects them.
    static async IAsyncEnumerable<TRecord> Map<TEntity, TRecord>(IQueryable<TEntity> query, Func<TEntity, TRecord> map,
        [EnumeratorCancellation] CancellationToken cancellationToken) where TEntity : class
    {
        await foreach (var entity in query.AsNoTracking().AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return map(entity);
    }

    static async IAsyncEnumerable<DocumentRecord> DocumentsAsync(KennyDb db, Func<DocumentAsset, string> file, Action<long> report,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long done = 0;
        Guid? after = null;
        while (true)
        {
            var query = db.Documents.AsNoTracking();
            if (after is { } cursor)
                query = query.Where(d => d.Id.CompareTo(cursor) > 0);
            // One query per kind of child and batch, not per document.
            var batch = await query.OrderBy(d => d.Id).Take(DocumentBatch).AsSplitQuery()
                .Include(d => d.Tags).Include(d => d.Fields).Include(d => d.Pages).Include(d => d.Assets).ThenInclude(a => a.Pages)
                .Include(d => d.Jobs).Include(d => d.ReviewEvidence).Include(d => d.Corrections)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var document in batch)
                yield return RecordMapping.ToRecord(document, file);
            done += batch.Count;
            report(done);
            if (batch.Count < DocumentBatch)
                yield break;
            after = batch[^1].Id;
        }
    }

    static IAsyncEnumerable<PageTextRecord> PageTextsAsync(KennyDb db) =>
        db.Set<DocumentPage>().SelectMany(p => p.Texts, (page, text) => new { page.DocumentId, page.Number, text.PageId, text.Engine, text.Text })
            .OrderBy(t => t.DocumentId).ThenBy(t => t.Number).ThenBy(t => t.Engine)
            .Select(t => new PageTextRecord { DocumentId = t.DocumentId, PageId = t.PageId, Engine = t.Engine, Text = t.Text })
            .AsAsyncEnumerable();

    static async IAsyncEnumerable<SettingsRecord> SettingsAsync(KennyDb db, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in db.Settings.AsNoTracking().OrderBy(r => r.Key).AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var record = new SettingsRecord { ChangedBy = row.ChangedBy, Changed = row.Changed };
            switch (row.Key)
            {
                case SettingsStore.GeneralKey when SettingsStore.ReadGeneral(row.Json) is { } general:
                    yield return record with
                    {
                        General = new GeneralSettingsRecord
                        {
                            DateFormat = general.DateFormat,
                            TimeFormat = general.TimeFormat,
                            DailyLimitUsd = general.DailyLimitUsd,
                            RetentionDays = general.RetentionDays,
                            SessionDays = general.SessionDays,
                        },
                    };
                    break;
                case SettingsStore.ScannersKey when SettingsStore.ReadScanners(row.Json) is { } scanners:
                    yield return record with { Scanners = [.. scanners.Select(s => new ScannerRecord { Name = s.Name, Url = s.Url, EsclRoot = s.EsclRoot })] };
                    break;
                case ArchiveContextStore.Key:
                    yield return record with { ArchiveContext = JsonElement.Parse(row.Json) };
                    break;
                case TagStore.ContextTagsKey:
                    yield return record with { ContextTagsAdded = true };
                    break;
                case DevelopmentReset.Key or InstanceRestorer.MarkerKey:
                    // How this installation got here, not a setting.
                    break;
                default:
                    // Leaving a section out must be a decision, never an accident.
                    throw new InvalidOperationException($"The export does not know the settings section {row.Key}.");
            }
        }
    }

    async Task<(FileTotals Originals, FileTotals Derivatives)> WriteBlobsAsync(ArchiveWriter writer, Dictionary<ArchiveBlob, string> files,
        FileProgress progress, CancellationToken cancellationToken)
    {
        long originals = 0, originalBytes = 0, derivatives = 0, derivativeBytes = 0;
        foreach (var (blob, extension) in files)
        {
            var sha256 = blob.Digest.ToString();
            try
            {
                await using var source = blobs.OpenUnverified(blob.Kind, sha256);
                var (actual, bytes) = await writer.WriteFileAsync(blob.PathWith(extension), CompressionLevel.NoCompression,
                    output => source.CopyToAsync(output, CopyBuffer, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (actual != sha256)
                    throw new InvalidDataException("A stored file does not match its checksum.");
                progress.Add(bytes);
                if (blob.Original)
                    (originals, originalBytes) = (originals + 1, originalBytes + bytes);
                else
                    (derivatives, derivativeBytes) = (derivatives + 1, derivativeBytes + bytes);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
            {
                await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                throw new TransferException(TransferProblem.SourceFileDamaged, await OwnerAsync(db, blob, cancellationToken).ConfigureAwait(false), exception);
            }
        }
        return (new FileTotals { Files = originals, Bytes = originalBytes }, new FileTotals { Files = derivatives, Bytes = derivativeBytes });
    }

    async Task<FileTotals> WriteJobFilesAsync(ArchiveWriter writer, List<string> doneJobs, string work, FileProgress progress,
        CancellationToken cancellationToken)
    {
        long count = 0, total = 0;
        async Task WriteAsync(string jobId, string name, string file)
        {
            await using var source = ArchiveBlobStore.ReadFile(file);
            var compression = Path.GetExtension(name) is ".json" or ".txt" ? CompressionLevel.Optimal : CompressionLevel.NoCompression;
            var (_, bytes) = await writer.WriteFileAsync($"{ArchiveFormat.JobFiles}{jobId}/{name}", compression,
                output => source.CopyToAsync(output, CopyBuffer, cancellationToken), cancellationToken).ConfigureAwait(false);
            progress.Add(bytes);
            count++;
            total += bytes;
        }

        foreach (var jobId in doneJobs)
        {
            try
            {
                foreach (var name in folders.Files(jobId))
                    await WriteAsync(jobId, name, folders.PathOf(jobId, name)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
            {
                throw new TransferException(TransferProblem.SourceFileDamaged, $"jobs/{jobId}", exception);
            }
        }
        foreach (var folder in Directory.EnumerateDirectories(work).Order(StringComparer.Ordinal))
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                await WriteAsync(Path.GetFileName(folder), Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'), file).ConfigureAwait(false);
        return new FileTotals { Files = count, Bytes = total };
    }

    sealed class FileProgress(Action<TransferProgress> report, long total)
    {
        long _done;

        public void Add(long bytes) => report(new(TransferPhase.WritingFiles, Bytes: _done += bytes, TotalBytes: total));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Export snapshot {Attempt} was discarded because an open job changed")]
    partial void LogSnapshotRetried(int attempt);
}
