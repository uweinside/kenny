using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Jobs;
using Kenny.Core.Paperless;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kenny.Core.Maintenance;

/// <summary>Clears application data and recovers interrupted resets at startup.</summary>
public sealed partial class DevelopmentReset(
    IHostEnvironment environment,
    IDbContextFactory<KennyDb> databases,
    IOptions<KennyOptions> options,
    IOptions<DevPaperlessImportOptions> importOptions,
    DatabaseConnection connection,
    DatabaseLeaseAccessor leaseAccessor,
    AccountService accounts,
    OperationGate operationGate,
    ResetNotifications notifications,
    SettingsStore settingsStore,
    ArchiveContextStore archiveContext,
    DevPaperlessImport import,
    TimeProvider time,
    ILogger<DevelopmentReset> logger)
{
    internal const string Key = "development-document-reset";
    const string Confirmation = "DELETE DOCUMENTS";

    sealed record Request(string State, string? Jobs, string? Archive, int Version = 0, string? Language = null);

    /// <summary>Resets application data without stopping the server.</summary>
    public Task<ResetResult> ResetAsync(SignedInUser? caller, string confirmation, CancellationToken cancellationToken) =>
        ResetAsync(caller, confirmation, null, cancellationToken);

    /// <summary>Resets application data and preserves the initiating circuit's confirmation.</summary>
    public async Task<ResetResult> ResetAsync(
        SignedInUser? caller, string confirmation, Guid? initiatingCircuit, CancellationToken cancellationToken)
    {
        if (confirmation != Confirmation || caller is null)
            return ResetResult.Refused;

        using var operation = await operationGate.BeginMaintenanceAsync(TimeSpan.FromSeconds(10), time, cancellationToken)
            .ConfigureAwait(false);
        if (operation is null)
            return ResetResult.Busy;
        var lease = leaseAccessor.Current;
        try
        {
            if (await accounts.CurrentAsync(caller.Id, caller.SecurityStamp, cancellationToken).ConfigureAwait(false) is not { IsAdmin: true } admin)
                return ResetResult.Refused;
            if (!await lease.TryResetLockAsync(cancellationToken).ConfigureAwait(false))
                return ResetResult.Busy;
            try
            {
                var (jobs, archive) = Paths();
                await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var row = await db.Settings.FindAsync([Key], cancellationToken).ConfigureAwait(false);
                if (row is not null)
                {
                    var existing = JsonSerializer.Deserialize<Request>(row.Json)
                        ?? throw new InvalidDataException("Invalid document reset request.");
                    if (existing.State == "pending" && (existing.Version != 1 || existing.Jobs != jobs || existing.Archive != archive))
                        return ResetResult.Refused;
                }
                if (row is null)
                {
                    row = new SettingRow { Key = Key, Json = "", ChangedBy = caller.Username, Changed = time.GetUtcNow() };
                    db.Settings.Add(row);
                }
                var request = new Request("pending", jobs, archive, Version: 1, admin.Language);
                row.Json = JsonSerializer.Serialize(request);
                row.ChangedBy = caller.Username;
                row.Changed = time.GetUtcNow();
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await CompleteAsync(db, row, request, cancellationToken).ConfigureAwait(false);
                await RefreshAfterResetAsync().ConfigureAwait(false);
                notifications.NotifyCompleted(initiatingCircuit);
            }
            finally
            {
                await lease.ReleaseResetLockAsync(CancellationToken.None).ConfigureAwait(false);
            }
            LogCompleted(logger);
            return ResetResult.Completed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or DbUpdateException or NpgsqlException or JsonException)
        {
            LogResetFailed(logger, exception.GetType().Name);
            return ResetResult.Failed;
        }
    }

    /// <summary>Completes a pending reset exclusively, or refuses to start if it cannot be completed safely.</summary>
    public async Task<bool> CompletePendingAsync(DatabaseLease lease, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Settings.FindAsync([Key], cancellationToken).ConfigureAwait(false);
        if (row is null)
            return false;
        var request = JsonSerializer.Deserialize<Request>(row.Json)
            ?? throw new InvalidDataException("Invalid development reset request.");
        if (request.State == "completed")
            return false;
        if (request.State != "pending")
            throw new InvalidDataException("Invalid development reset state.");
        if (!await lease.TryResetLockAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Stop every other Kenny process before completing the development reset.");
        try
        {
            await CompleteAsync(db, row, request, cancellationToken).ConfigureAwait(false);
            if (request.Version == 1)
                await RefreshAfterResetAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            await lease.ReleaseResetLockAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    async Task CompleteAsync(KennyDb db, SettingRow row, Request request, CancellationToken cancellationToken)
    {
        var (jobs, archive) = Paths();
        if (request.Jobs != jobs || request.Archive != archive)
            throw new InvalidOperationException("Storage paths changed after the document reset was requested.");
        if (request.Version is not (0 or 1))
            throw new InvalidDataException("Unsupported document reset version.");
        var jobFolders = JobFoldersToDelete(jobs);
        var blobFiles = BlobFilesToDelete(archive);
        foreach (var folder in jobFolders)
            Directory.Delete(folder, recursive: true);
        foreach (var file in blobFiles)
            File.Delete(file);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (request.Version == 0)
        {
            // A reset started by an older Kenny keeps tag definitions that did not exist when its behaviour was decided.
            await db.Database.ExecuteSqlRawAsync("""
                DELETE FROM maintenance_sessions;
                DELETE FROM research_workspaces;
                DELETE FROM paperless_import_jobs;
                DELETE FROM documents;
                DELETE FROM jobs;
                DELETE FROM correspondents;
                DELETE FROM document_types;
                DELETE FROM document_tags AS t
                WHERE t.rule = '' AND t.exclusion = '' AND t.mode = 'Prefill'
                    AND NOT EXISTS (SELECT 1 FROM document_tag_subjects AS s WHERE s.tag_id = t.id);
                DELETE FROM document_fields;
                """, cancellationToken).ConfigureAwait(false);
            row.Json = JsonSerializer.Serialize(new Request("completed", null, null));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await PreserveSpendingFloorAsync(db, cancellationToken).ConfigureAwait(false);
            await ClearTablesAsync(db, transaction.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE accounts SET last_sign_in = NULL, last_scanner = NULL, last_preset = NULL;
                """, cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            await DefaultTags.SeedAsync(db, request.Language, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task PreserveSpendingFloorAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var local = time.GetLocalNow();
        var date = DateOnly.FromDateTime(local.Date);
        var midnight = new DateTimeOffset(local.Date, local.Offset).ToUniversalTime();
        var costs = await db.Costs.Where(cost => cost.Time >= midnight)
            .SumAsync(cost => cost.MicroUsd, cancellationToken).ConfigureAwait(false);
        var accounts = await db.Accounts.ToListAsync(cancellationToken).ConfigureAwait(false);
        var previous = accounts.Where(account => account.DailySpendFloorDate == date)
            .Select(account => account.DailySpendFloorMicroUsd).DefaultIfEmpty().Max();
        var floor = checked(previous + costs);
        foreach (var account in accounts)
        {
            account.DailySpendFloorDate = date;
            account.DailySpendFloorMicroUsd = floor;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    static async Task ClearTablesAsync(KennyDb db, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT c.relname
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p')
              AND c.relname NOT IN ('accounts', '__EFMigrationsHistory')
              AND NOT EXISTS (
                  SELECT 1 FROM pg_catalog.pg_depend d
                  WHERE d.classid = 'pg_catalog.pg_class'::regclass
                    AND d.objid = c.oid AND d.deptype = 'e'
              );
            """;
        var tables = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            using var quote = new NpgsqlCommandBuilder();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                tables.Add(quote.QuoteIdentifier(reader.GetString(0)));
        }
        if (tables.Count == 0)
            throw new InvalidOperationException("No application tables were found for reset.");
        command.CommandText = "TRUNCATE TABLE " + string.Join(", ", tables) + " RESTART IDENTITY";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task RefreshAfterResetAsync()
    {
        import.ForgetStatus();
        archiveContext.ForgetStoredContext();
        await settingsStore.ReloadAfterResetAsync(CancellationToken.None).ConfigureAwait(false);
    }

    (string Jobs, string Archive) Paths()
    {
        var settings = options.Value;
        var jobs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Jobs.Folder));
        var archive = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Archive.Folder));
        var keys = Path.GetFullPath(settings.SignIn.KeyFolder);
        var context = Path.GetFullPath(settings.Context.File);
        var export = FullPath(importOptions.Value.PaperlessExportFolder);
        var protectedFiles = new[] { context, FullPath(settings.Mistral.KeyFile),
            FullPath(settings.Paperless.TokenFile), FullPath(connection.Options.PasswordFile) };
        if (UnsafeRoot(jobs) || UnsafeRoot(archive) || Overlaps(jobs, archive)
            || Overlaps(jobs, keys) || Overlaps(archive, keys)
            || Overlaps(jobs, export) || Overlaps(archive, export)
            || protectedFiles.Any(path => Contains(jobs, path) || Contains(archive, path)))
            throw new InvalidOperationException("Document storage paths are unsafe for a development reset.");
        StoragePathSafety.CheckAncestors(jobs);
        StoragePathSafety.CheckAncestors(archive);
        StoragePathSafety.CheckAncestors(keys);
        StoragePathSafety.CheckAncestors(export);
        foreach (var path in protectedFiles)
            StoragePathSafety.CheckAncestors(path);
        return (jobs, archive);
    }

    string FullPath(string path) => Path.GetFullPath(HomePath.Expand(path), environment.ContentRootPath);

    static bool UnsafeRoot(string path) =>
        path == Path.GetPathRoot(path) || path == Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    static bool Contains(string root, string path) =>
        path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    static bool Overlaps(string first, string second) => Contains(first, second) || Contains(second, first);

    static List<string> JobFoldersToDelete(string root)
    {
        if (!Directory.Exists(root))
            return [];
        var folders = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (!JobFolders.IsValidId(Path.GetFileName(entry)) || !Directory.Exists(entry))
                throw new IOException("Unexpected entry in the jobs folder.");
            StoragePathSafety.CheckDirectoryTree(entry);
            folders.Add(entry);
        }
        return folders;
    }

    static List<string> BlobFilesToDelete(string root)
    {
        if (!Directory.Exists(root))
            return [];
        var files = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(entry);
            if (name is not ("originals" or "derivatives" or "thumbnails-v1") || !Directory.Exists(entry)
                || (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected entry in the archive folder.");
            foreach (var file in Directory.EnumerateFileSystemEntries(entry))
            {
                var attributes = File.GetAttributes(file);
                var fileName = Path.GetFileName(file);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                    || !(fileName.Length == 64 && fileName.All(char.IsAsciiHexDigitLower)
                        || fileName.Length == 37 && fileName.StartsWith(".tmp-", StringComparison.Ordinal)
                            && fileName[5..].All(char.IsAsciiHexDigitLower)))
                    throw new IOException("Unexpected entry in the archive blob folder.");
                files.Add(file);
            }
        }
        return files;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The application data reset completed")]
    static partial void LogCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The application data reset failed ({ErrorType})")]
    static partial void LogResetFailed(ILogger logger, string errorType);
}
