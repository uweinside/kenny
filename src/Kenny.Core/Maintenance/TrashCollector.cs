using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Core.Maintenance;

/// <summary>
/// The administrator's garbage collection (decision 29): permanently removes every document in the trash, the
/// accepted scan jobs that belong only to them, and their files. It runs while Kenny holds the exclusive lock, so no
/// upload, job, filing or import can add a reference to a file while it is being deleted.
/// </summary>
public sealed partial class TrashCollector(
    IDbContextFactory<KennyDb> databases,
    DatabaseLeaseAccessor leaseAccessor,
    AccountService accounts,
    OperationGate operationGate,
    ArchiveBlobStore blobs,
    JobFolders folders,
    JobEvents jobEvents,
    TimeProvider time,
    ILogger<TrashCollector> logger)
{
    public const string Confirmation = "EMPTY TRASH";
    const string ScanSource = "scan";
    const int RemovalBatch = 100;

    /// <summary>Counts what a run would remove, for a current administrator only; otherwise null.</summary>
    public async Task<TrashCollectionPreview?> PreviewAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null
            || await accounts.CurrentAsync(caller.Id, caller.SecurityStamp, cancellationToken).ConfigureAwait(false)
                is not { IsAdmin: true })
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await PreviewAsync(db, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Empties the trash of every account. <paramref name="expectedDocuments"/> and <paramref name="expectedLatest"/>
    /// are what the administrator was shown; when the trash changed since, the run changes nothing.
    /// </summary>
    public async Task<TrashCollectionResult> RunAsync(
        SignedInUser? caller,
        string confirmation,
        int expectedDocuments,
        DateTimeOffset? expectedLatest,
        CancellationToken cancellationToken)
    {
        if (confirmation != Confirmation || caller is null)
            return new(TrashCollectionStatus.Refused);

        using var operation = await operationGate.BeginMaintenanceAsync(TimeSpan.FromSeconds(10), time, cancellationToken)
            .ConfigureAwait(false);
        if (operation is null)
            return new(TrashCollectionStatus.Busy);
        var lease = leaseAccessor.Current;
        try
        {
            if (await accounts.CurrentAsync(caller.Id, caller.SecurityStamp, cancellationToken).ConfigureAwait(false)
                is not { IsAdmin: true })
                return new(TrashCollectionStatus.Refused);
            if (!await lease.TryResetLockAsync(cancellationToken).ConfigureAwait(false))
                return new(TrashCollectionStatus.Busy);
            try
            {
                return await CollectAsync(expectedDocuments, expectedLatest, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await lease.ReleaseResetLockAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or DbUpdateException or NpgsqlException or JsonException)
        {
            LogFailed(exception.GetType().Name);
            return new(TrashCollectionStatus.Failed);
        }
    }

    async Task<TrashCollectionResult> CollectAsync(
        int expectedDocuments, DateTimeOffset? expectedLatest, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        await using (var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var preview = await PreviewAsync(db, cancellationToken).ConfigureAwait(false);
            if (preview.Documents != expectedDocuments || preview.LatestTrashedAt != expectedLatest)
            {
                LogChanged();
                return new(TrashCollectionStatus.Changed);
            }
        }

        var failed = new HashSet<long>();
        var files = await RemoveRecordedAsync(failed, cancellationToken).ConfigureAwait(false);
        var (documents, jobs) = await CommitAsync(cancellationToken).ConfigureAwait(false);
        files += await RemoveRecordedAsync(failed, cancellationToken).ConfigureAwait(false);
        foreach (var jobId in jobs)
            jobEvents.Raise(jobId);

        int leftovers;
        await using (var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            leftovers = await db.PendingRemovals.CountAsync(cancellationToken).ConfigureAwait(false);
        var elapsed = (long)time.GetElapsedTime(started).TotalMilliseconds;
        LogCompleted(documents, jobs.Count, files, leftovers, elapsed);
        return new(leftovers == 0 ? TrashCollectionStatus.Completed : TrashCollectionStatus.CompletedWithLeftovers,
            documents, jobs.Count, files, leftovers);
    }

    /// <summary>
    /// Writes the tombstones and the removal records and deletes the rows in one transaction. Files are deleted only
    /// after the commit, so a crash leaves records for the next run and never rows pointing to missing files.
    /// </summary>
    async Task<(int Documents, IReadOnlyList<string> Jobs)> CommitAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var ids = await db.Documents.Where(d => d.TrashedAt != null).Select(d => d.Id)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var jobs = await RemovableJobs(db).Select(j => new { j.Id, j.OriginalSha256 }).OrderBy(j => j.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (ids.Length == 0)
            return (0, []);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO document_source_tombstones (id, source, source_item_id, source_part, deleted_at)
            SELECT gen_random_uuid(), d.source, d.source_item_id, d.source_part, {now}
            FROM documents AS d
            WHERE d.trashed_at IS NOT NULL
            ON CONFLICT DO NOTHING;
            INSERT INTO pending_removals (kind, "key", recorded)
            SELECT DISTINCT CASE WHEN a.kind = 'Original' THEN 'Original' ELSE 'Derivative' END, a.sha256, {now}
            FROM document_assets AS a
            JOIN documents AS d ON d.id = a.document_id
            WHERE d.trashed_at IS NOT NULL
            ON CONFLICT DO NOTHING;
            UPDATE paperless_import_checkpoints
            SET state = 'PermanentlyDeleted', document_id = NULL
            WHERE document_id IN (SELECT id FROM documents WHERE trashed_at IS NOT NULL);
            """, cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pending_removals (kind, "key", recorded)
                VALUES ('JobFolder', {job.Id}, {now})
                ON CONFLICT DO NOTHING
                """, cancellationToken).ConfigureAwait(false);
            if (job.OriginalSha256 is { } original)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO pending_removals (kind, "key", recorded)
                    VALUES ('Original', {original}, {now})
                    ON CONFLICT DO NOTHING
                    """, cancellationToken).ConfigureAwait(false);
            }
        }

        await RemoveMaintenanceContentAsync(db, ids, now, cancellationToken).ConfigureAwait(false);
        var documents = await db.Documents.Where(d => d.TrashedAt != null)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var jobIds = jobs.Select(j => j.Id).ToArray();
        if (jobIds.Length > 0)
            await db.Jobs.Where(j => jobIds.Contains(j.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (documents, jobIds);
    }

    /// <summary>
    /// Maintenance items keep evidence and document IDs, and their changes keep drafts, without a foreign key. An
    /// item that names a removed document goes as a whole; a session whose remaining items are all decided completes.
    /// </summary>
    static async Task RemoveMaintenanceContentAsync(
        KennyDb db, Guid[] ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await db.Set<MaintenanceSessionChange>().Where(c => ids.Contains(c.DocumentId))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var items = await db.Set<MaintenanceSessionItem>().Where(i => i.DocumentIds.Any(id => ids.Contains(id)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (items.Count == 0)
            return;
        var sessionIds = items.Select(i => i.SessionId).Distinct().ToArray();
        db.RemoveRange(items);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await db.Set<MaintenanceSession>().Include(s => s.Items)
            .Where(s => sessionIds.Contains(s.Id) && s.State != MaintenanceSessionState.Completed)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var session in sessions.Where(s => s.Items.All(i => i.State == MaintenanceSessionItemState.Decided)))
        {
            session.State = MaintenanceSessionState.Completed;
            session.Updated = now;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes each recorded file or folder that nothing refers to any more, then its record. A record whose file
    /// cannot be deleted stays for the next run. Nothing outside the records is ever deleted: after a restore of an
    /// older database, unreferenced files may well be newer originals.
    /// </summary>
    async Task<int> RemoveRecordedAsync(HashSet<long> failed, CancellationToken cancellationToken, int limit = int.MaxValue)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var pending = await db.PendingRemovals.Where(r => !failed.Contains(r.Id)).OrderBy(r => r.Id).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        var unsaved = 0;
        foreach (var item in pending)
        {
            if (!await ReferencedAsync(db, item, cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Delete(item);
                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    failed.Add(item.Id);
                    LogLeftover(item.Kind, exception.GetType().Name);
                    continue;
                }
            }
            db.PendingRemovals.Remove(item);
            // After a crash in between, the records are still there and their missing files count as deleted.
            if (++unsaved == RemovalBatch)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                unsaved = 0;
            }
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Finishes recorded removals without collecting anything, after a restore that did not complete. It takes the
    /// exclusive lock for a few files at a time, so Kenny stays usable. Returns whether nothing is left over; whatever
    /// remains is recorded and goes with the next run.
    /// </summary>
    internal async Task<bool> RemoveLeftoversAsync(TimeSpan patience, CancellationToken cancellationToken)
    {
        var failed = new HashSet<long>();
        var waiting = time.GetTimestamp();
        while (true)
        {
            using (var operation = await operationGate.BeginMaintenanceAsync(TimeSpan.FromSeconds(10), time, cancellationToken).ConfigureAwait(false))
            {
                if (operation is not null && await leaseAccessor.Current.TryResetLockAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        await RemoveRecordedAsync(failed, cancellationToken, RemovalBatch).ConfigureAwait(false);
                        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                        if (!await db.PendingRemovals.AnyAsync(r => !failed.Contains(r.Id), cancellationToken).ConfigureAwait(false))
                            return failed.Count == 0;
                    }
                    finally
                    {
                        await leaseAccessor.Current.ReleaseResetLockAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    waiting = time.GetTimestamp();
                }
            }
            if (time.GetElapsedTime(waiting) > patience)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(20), time, cancellationToken).ConfigureAwait(false);
        }
    }

    void Delete(PendingRemoval item)
    {
        switch (item.Kind)
        {
            case PendingRemovalKind.Original:
                blobs.DeleteOriginal(item.Key);
                break;
            case PendingRemovalKind.Derivative:
                blobs.DeleteDerivative(item.Key);
                break;
            case PendingRemovalKind.JobFolder:
                if (!JobFolders.IsValidId(item.Key))
                    throw new IOException("A recorded job folder has an invalid job ID.");
                folders.DeleteChecked(item.Key);
                break;
            default:
                throw new IOException("Unknown recorded removal.");
        }
    }

    static async Task<bool> ReferencedAsync(KennyDb db, PendingRemoval item, CancellationToken cancellationToken) =>
        item.Kind switch
        {
            // Originals and derivatives are separate namespaces; an upload's job refers to its original until it goes.
            PendingRemovalKind.Original =>
                await db.Set<DocumentAsset>().AnyAsync(a => a.Kind == DocumentAssetKind.Original && a.Sha256 == item.Key,
                    cancellationToken).ConfigureAwait(false)
                || await db.Jobs.AnyAsync(j => j.OriginalSha256 == item.Key, cancellationToken).ConfigureAwait(false),
            PendingRemovalKind.Derivative =>
                await db.Set<DocumentAsset>().AnyAsync(a => a.Kind != DocumentAssetKind.Original && a.Sha256 == item.Key,
                    cancellationToken).ConfigureAwait(false),
            PendingRemovalKind.JobFolder =>
                await db.Jobs.AnyAsync(j => j.Id == item.Key, cancellationToken).ConfigureAwait(false),
            _ => true,
        };

    static async Task<TrashCollectionPreview> PreviewAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var trashed = db.Documents.Where(d => d.TrashedAt != null);
        var documents = await trashed.CountAsync(cancellationToken).ConfigureAwait(false);
        var latest = await trashed.MaxAsync(d => d.TrashedAt, cancellationToken).ConfigureAwait(false);
        var jobs = await RemovableJobs(db).CountAsync(cancellationToken).ConfigureAwait(false);
        var leftovers = await db.PendingRemovals.CountAsync(cancellationToken).ConfigureAwait(false);
        return new(documents, jobs, leftovers, latest);
    }

    /// <summary>
    /// Accepted scan jobs linked to a trashed document and to no remaining one, through <c>document_jobs</c>,
    /// <c>jobs.document_id</c> or the <c>scan</c> source key. Jobs in any other state always stay.
    /// </summary>
    static IQueryable<Job> RemovableJobs(KennyDb db)
    {
        var trashed = db.Documents.Where(d => d.TrashedAt != null);
        var remaining = db.Documents.Where(d => d.TrashedAt == null);
        var links = db.Set<DocumentJob>();
        return db.Jobs.Where(j => j.State == JobState.Done
            && (links.Any(l => l.JobId == j.Id && trashed.Any(d => d.Id == l.DocumentId))
                || trashed.Any(d => d.Id == j.DocumentId || d.Source == ScanSource && d.SourceItemId == j.Id))
            && !links.Any(l => l.JobId == j.Id && remaining.Any(d => d.Id == l.DocumentId))
            && !remaining.Any(d => d.Id == j.DocumentId || d.Source == ScanSource && d.SourceItemId == j.Id));
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Garbage collection removed {Documents} documents, {Jobs} jobs and {Files} files; {Leftovers} left over ({ElapsedMs} ms)")]
    partial void LogCompleted(int documents, int jobs, int files, int leftovers, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Garbage collection skipped: the trash changed since it was shown")]
    partial void LogChanged();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Garbage collection kept a {Kind} record for the next run ({ErrorType})")]
    partial void LogLeftover(PendingRemovalKind kind, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Garbage collection failed ({ErrorType})")]
    partial void LogFailed(string errorType);
}
