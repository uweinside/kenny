using System.Globalization;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Maintenance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Core.Transfer;

/// <summary>
/// Exports, checks and restores portable archives in the background, one operation at a time and independent of any
/// browser. Every call checks that the caller is still an administrator: an export contains the private documents of
/// every account.
/// </summary>
public sealed partial class TransferService : IHostedService, IDisposable
{
    static readonly TimeSpan s_expiryCheck = TimeSpan.FromMinutes(30);
    static readonly TransferOptions s_noLimits = new() { MaxArchiveGb = 1_000_000, MaxFiles = int.MaxValue };

    readonly InstanceExporter _exporter;
    readonly InstanceRestorer _restorer;
    readonly ArchiveUpload _upload;
    readonly TransferFolder _folder;
    readonly AccountService _accounts;
    readonly OperationGate _gate;
    readonly TimeProvider _time;
    readonly ILogger<TransferService> _logger;

    readonly Lock _lock = new();

    // Held for every change of the upload and for starting to read it, so that nothing replaces a file that is being read.
    readonly SemaphoreSlim _uploading = new(1, 1);
    readonly CancellationTokenSource _stopping = new();
    TransferStatus _status = new();
    CancellationTokenSource? _cancel;
    Task _work = Task.CompletedTask;
    Task _expiry = Task.CompletedTask;
    bool _disposed;

    internal TransferService(InstanceExporter exporter, InstanceRestorer restorer, ArchiveUpload upload, TransferFolder folder,
        AccountService accounts, OperationGate gate, TimeProvider time, ILogger<TransferService> logger)
    {
        _exporter = exporter;
        _restorer = restorer;
        _upload = upload;
        _folder = folder;
        _accounts = accounts;
        _gate = gate;
        _time = time;
        _logger = logger;
    }

    /// <summary>The current status, or null for anyone but a current administrator.</summary>
    public async Task<TransferStatus?> GetAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return null;
        lock (_lock)
            return _status with { Upload = _upload.Current };
    }

    public async Task<TransferCommandResult> StartExportAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return TransferCommandResult.Refused;
        return Start(TransferActivity.Exporting, caller!.Id, status => status with { ExportFailure = null }, ExportAsync,
            (status, failure) => status with { ExportFailure = failure });
    }

    /// <summary>The file of the current export, for a download, or null when there is no such export for this caller.</summary>
    public async Task<(string Path, ExportInfo Info)?> OpenExportAsync(SignedInUser? caller, Guid id, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return null;
        ExportInfo? info;
        lock (_lock)
            info = _status.Export;
        if (info is null || info.Id != id || info.Expires <= _time.GetUtcNow())
            return null;
        var path = Path.Combine(_folder.Exports, info.FileName);
        if (!File.Exists(path))
            return null;
        LogDownloaded(id, caller!.Id);
        return (path, info);
    }

    public async Task<TransferCommandResult> DeleteExportAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return TransferCommandResult.Refused;
        lock (_lock)
        {
            if (_status.Activity == TransferActivity.Exporting)
                return TransferCommandResult.Busy;
            DeleteExports(except: null);
            _status = _status with { Export = null };
        }
        return TransferCommandResult.Accepted;
    }

    /// <summary>Starts an upload, or continues the one of the same file.</summary>
    public async Task<UploadResult> BeginUploadAsync(SignedInUser? caller, string fileName, long bytes, long lastModified, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false) || string.IsNullOrWhiteSpace(fileName) || bytes < 1)
            return new(null);
        await _uploading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The answer to the last piece can get lost. The browser then asks again while the check is already running.
            if (IsImporting())
                return _upload.Find(fileName, bytes, lastModified) is { IsComplete: true } done ? new(done) : new(null, new(TransferProblem.Busy));
            var previous = _upload.Current?.Id;
            var upload = await _upload.BeginAsync(fileName, bytes, lastModified, cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                if (upload.Id != previous)
                    _status = _status with { Summary = null, ImportFailure = null };
            }
            if (upload.IsComplete)
                StartCheck(caller!);
            return new(upload);
        }
        catch (Exception exception) when (exception is TransferException or IOException or UnauthorizedAccessException)
        {
            return new(null, Explain(exception));
        }
        finally
        {
            _uploading.Release();
        }
    }

    /// <summary>
    /// Stores a piece of the upload; the last one starts the check. The result says how much is stored, also when the
    /// piece was not the next one. A connection that breaks throws, after keeping what arrived.
    /// </summary>
    public async Task<UploadResult> AppendAsync(SignedInUser? caller, Guid id, long offset, Stream piece, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return new(null);
        await _uploading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsImporting())
                return new(null, new(TransferProblem.Busy));
            var upload = await _upload.AppendAsync(id, offset, piece, cancellationToken).ConfigureAwait(false);
            if (upload is { IsComplete: true })
                StartCheck(caller!);
            return new(upload);
        }
        catch (Exception exception) when (exception is TransferException or UnauthorizedAccessException
            || exception is IOException io && TransferFolder.IsDiskFull(io))
        {
            return new(null, Explain(exception));
        }
        finally
        {
            _uploading.Release();
        }
    }

    /// <summary>Checks the uploaded archive again, for example after a restart or a change here.</summary>
    public async Task<TransferCommandResult> CheckAsync(SignedInUser? caller, CancellationToken cancellationToken) =>
        await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false)
            ? await WithUploadAsync(() => _upload.Current is { IsComplete: true } ? StartCheck(caller!) : TransferCommandResult.Refused, cancellationToken).ConfigureAwait(false)
            : TransferCommandResult.Refused;

    public async Task<TransferCommandResult> DiscardUploadAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return TransferCommandResult.Refused;
        return await WithUploadAsync(() =>
        {
            if (IsImporting())
                return TransferCommandResult.Busy;
            _upload.Discard();
            lock (_lock)
                _status = _status with { Summary = null, ImportFailure = null };
            return TransferCommandResult.Accepted;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores the archive whose check produced <paramref name="fingerprint"/>.</summary>
    public async Task<TransferCommandResult> RestoreAsync(SignedInUser? caller, string fingerprint, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return TransferCommandResult.Refused;
        return await WithUploadAsync(() =>
        {
            ArchiveSummary? summary;
            lock (_lock)
                summary = _status.Summary;
            if (summary is null || summary.Fingerprint != fingerprint || summary.Blockers.Count > 0)
                return TransferCommandResult.Refused;
            return Start(TransferActivity.Restoring, caller!.Id, status => status with { ImportFailure = null, Restored = null },
                token => RestoreAsync(caller, summary, token), (status, failure) => status with { ImportFailure = failure });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the running operation. An export or restore that stops leaves nothing behind.</summary>
    public async Task<TransferCommandResult> CancelAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return TransferCommandResult.Refused;
        lock (_lock)
        {
            if (_cancel is null || _status.Activity == TransferActivity.CleaningUp)
                return TransferCommandResult.Refused;
            _cancel.Cancel();
        }
        return TransferCommandResult.Accepted;
    }

    async Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        var (interrupted, restored) = await _restorer.ReadMarkerAsync(cancellationToken).ConfigureAwait(false);
        _status = new() { Restored = restored };
        try
        {
            _folder.EmptyWork();
            foreach (var partial in Directory.EnumerateFiles(_folder.Exports, "*.partial*"))
                File.Delete(partial);
            await _upload.LoadAsync(cancellationToken).ConfigureAwait(false);
            var export = await LoadExportAsync(cancellationToken).ConfigureAwait(false);
            DeleteExports(except: export?.FileName);
            _status = _status with { Export = export };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Kenny is still useful without this page; using it reports the problem again.
            LogUnavailable(exception.GetType().Name);
        }
        if (interrupted)
        {
            LogInterrupted();
            Start(TransferActivity.CleaningUp, 0, status => status with { ImportFailure = new(TransferProblem.Interrupted) },
                _restorer.CleanUpAsync, (status, failure) => status with { ImportFailure = failure });
        }
        _expiry = ExpireAsync(_stopping.Token);
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task work;
        lock (_lock)
        {
            // A host that failed to start disposes its services before it stops them.
            if (_disposed)
                return;
            _stopping.Cancel();
            work = _work;
        }
        await Task.WhenAll(work, _expiry).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits for the running operation; for tests and future commands without a page.</summary>
    internal Task WaitAsync()
    {
        lock (_lock)
            return _work;
    }

    TransferCommandResult StartCheck(SignedInUser caller) =>
        Start(TransferActivity.Checking, caller.Id, status => status with { Summary = null, ImportFailure = null }, async token =>
        {
            var summary = await _restorer.CheckAsync(_upload.ArchivePath, caller.Username, Report, token).ConfigureAwait(false);
            lock (_lock)
                _status = _status with { Summary = summary };
        }, (status, failure) => status with { ImportFailure = failure });

    TransferCommandResult Start(TransferActivity activity, int accountId, Func<TransferStatus, TransferStatus> begin,
        Func<CancellationToken, Task> work, Func<TransferStatus, TransferFailure?, TransferStatus> fail)
    {
        lock (_lock)
        {
            if (_status.Activity != TransferActivity.None || _stopping.IsCancellationRequested)
                return TransferCommandResult.Busy;
            var cancel = _cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            _status = begin(_status) with { Activity = activity, Progress = new(TransferPhase.Preparing) };
            _work = Task.Run(() => RunAsync(activity, accountId, work, fail, cancel), CancellationToken.None);
            return TransferCommandResult.Accepted;
        }
    }

    async Task RunAsync(TransferActivity activity, int accountId, Func<CancellationToken, Task> work,
        Func<TransferStatus, TransferFailure?, TransferStatus> fail, CancellationTokenSource cancel)
    {
        var started = _time.GetTimestamp();
        LogStarted(activity, accountId);
        var stopped = false;
        TransferFailure? failure = null;
        try
        {
            await work(cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            stopped = true;
            failure = _stopping.IsCancellationRequested ? new(TransferProblem.Interrupted) : null;
        }
        catch (Exception exception)
        {
            stopped = true;
            failure = Explain(exception);
            LogFailed(activity, failure.Problem, exception.GetType().Name);
        }
        lock (_lock)
        {
            _status = (stopped ? fail(_status, failure) : _status) with { Activity = TransferActivity.None, Progress = null };
            _cancel = null;
        }
        cancel.Dispose();
        var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        if (!stopped)
            LogFinished(activity, elapsed);
    }

    async Task ExportAsync(CancellationToken cancellationToken)
    {
        // Whole seconds: the time is also the file name.
        DateTimeOffset Now() => DateTimeOffset.FromUnixTimeSeconds(_time.GetUtcNow().ToUnixTimeSeconds());
        string NameAt(DateTimeOffset time) => $"kenny-export-{time.ToString("yyyy-MM-dd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.zip";
        var created = Now();
        // A small instance exports twice in a second. No name may stand for two archives, or a download could mix them.
        while (File.Exists(Path.Combine(_folder.Exports, NameAt(created))))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, cancellationToken).ConfigureAwait(false);
            created = Now();
        }
        var name = NameAt(created);
        var target = Path.Combine(_folder.Exports, name);
        var partial = target + ".partial";
        try
        {
            ExportInfo info;
            // Holds off garbage collection and reset, which could remove a file before it is copied. Nothing else waits.
            using (await _gate.EnterAsync(cancellationToken).ConfigureAwait(false))
            {
                var manifest = await _exporter.ExportAsync(partial, Guid.NewGuid(), created, Report, cancellationToken).ConfigureAwait(false);
                info = new(manifest.ExportId, name, created, _time.GetUtcNow().AddHours(_folder.Limits.RetentionHours),
                    manifest.Data.First(d => d.Path == V1.DataFiles.Documents).Records,
                    manifest.Originals.Files + manifest.Derivatives.Files + manifest.JobFiles.Files, new FileInfo(partial).Length);
            }
            // Reads the finished file back in full: an archive that does not pass its own check is never offered.
            await using (var written = await ArchiveReader.OpenAsync(partial, s_noLimits, cancellationToken).ConfigureAwait(false))
                await written.CheckFilesAsync((done, total) => Report(new(TransferPhase.CheckingFiles, Bytes: done, TotalBytes: total)), cancellationToken).ConfigureAwait(false);
            // The description goes first. An archive without one never counts as an export.
            await TransferFolder.WriteAsync(target + ".json", JsonSerializer.Serialize(info), cancellationToken).ConfigureAwait(false);
            File.Move(partial, target);
            lock (_lock)
            {
                DeleteExports(except: name);
                _status = _status with { Export = info };
            }
        }
        finally
        {
            File.Delete(partial);
            _folder.EmptyWork();
        }
    }

    async Task RestoreAsync(SignedInUser caller, ArchiveSummary summary, CancellationToken cancellationToken)
    {
        RestoreResult? result;
        // The same archive may have been restored here before, and this Kenny emptied since.
        var (_, previous) = await _restorer.ReadMarkerAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            result = await _restorer.RestoreAsync(_upload.ArchivePath, summary.Fingerprint, caller.Username, Report, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            lock (_lock)
                _status = _status with { Activity = TransferActivity.CleaningUp, Progress = null };
            // While Kenny stops there is no time for this; the next start finds the marker and does it.
            if (_stopping.IsCancellationRequested)
                throw;
            await _restorer.CleanUpAsync(_stopping.Token).ConfigureAwait(false);
            // The connection can break after PostgreSQL committed. Its record of the restore says what really happened.
            (_, result) = await _restorer.ReadMarkerAsync(_stopping.Token).ConfigureAwait(false);
            if (result is null || result == previous)
                throw;
            await _restorer.RefreshAsync().ConfigureAwait(false);
            LogConfirmedLate(exception.GetType().Name);
        }
        // Nobody else changes the upload while a restore runs.
        _upload.Discard();
        lock (_lock)
            _status = _status with { Restored = result, Summary = null };
    }

    void Report(TransferProgress progress)
    {
        lock (_lock)
            _status = _status with { Progress = progress };
    }

    static TransferFailure Explain(Exception exception) => exception switch
    {
        TransferException transfer => transfer.Failure,
        IOException io when TransferFolder.IsDiskFull(io) => new(TransferProblem.NotEnoughSpace),
        IOException or UnauthorizedAccessException => new(TransferProblem.StorageFailed),
        NpgsqlException or DbUpdateException => new(TransferProblem.DatabaseFailed),
        _ when exception.InnerException is NpgsqlException => new(TransferProblem.DatabaseFailed),
        _ => new(TransferProblem.Error, exception.GetType().Name),
    };

    async Task<ExportInfo?> LoadExportAsync(CancellationToken cancellationToken)
    {
        ExportInfo? latest = null;
        foreach (var archive in Directory.EnumerateFiles(_folder.Exports, "*.zip"))
        {
            if (!File.Exists(archive + ".json"))
                continue;
            var info = JsonSerializer.Deserialize<ExportInfo>(await File.ReadAllTextAsync(archive + ".json", cancellationToken).ConfigureAwait(false));
            if (info is not null && info.FileName == Path.GetFileName(archive) && info.Expires > _time.GetUtcNow() && info.Created > (latest?.Created ?? default))
                latest = info;
        }
        return latest;
    }

    // Only the latest export is kept. A download that is still running keeps its open file.
    void DeleteExports(string? except)
    {
        foreach (var file in Directory.EnumerateFiles(_folder.Exports))
        {
            var name = Path.GetFileName(file);
            if (except is null || name != except && name != except + ".json")
                File.Delete(file);
        }
    }

    async Task ExpireAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(s_expiryCheck, _time);
        try
        {
            do
            {
                try
                {
                    await ExpireNowAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    LogExpiryFailed(exception.GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Kenny is stopping.
        }
    }

    internal async Task ExpireNowAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_status.Activity != TransferActivity.None)
                return;
            if (_status.Export is { } export && export.Expires <= _time.GetUtcNow())
            {
                DeleteExports(except: null);
                _status = _status with { Export = null };
                LogExpired("export");
            }
        }
        await WithUploadAsync(() =>
        {
            if (!IsImporting() && _upload.Current is not null && _upload.LastActivity.AddHours(_folder.Limits.RetentionHours) <= _time.GetUtcNow())
            {
                _upload.Discard();
                lock (_lock)
                    _status = _status with { Summary = null };
                LogExpired("upload");
            }
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    async Task<T> WithUploadAsync<T>(Func<T> change, CancellationToken cancellationToken)
    {
        await _uploading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return change();
        }
        finally
        {
            _uploading.Release();
        }
    }

    bool IsImporting()
    {
        lock (_lock)
            return _status.Activity is TransferActivity.Checking or TransferActivity.Restoring or TransferActivity.CleaningUp;
    }

    async Task<bool> IsAdminAsync(SignedInUser? caller, CancellationToken cancellationToken) =>
        caller is not null
        && await _accounts.CurrentAsync(caller.Id, caller.SecurityStamp, cancellationToken).ConfigureAwait(false) is { IsAdmin: true };

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _stopping.Cancel();
            _stopping.Dispose();
            _uploading.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Activity} started by account {AccountId}")]
    partial void LogStarted(TransferActivity activity, int accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Activity} finished after {ElapsedMs} ms")]
    partial void LogFinished(TransferActivity activity, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Activity} failed: {Problem} ({ErrorType})")]
    partial void LogFailed(TransferActivity activity, TransferProblem problem, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Export {ExportId} opened for download by account {AccountId}")]
    partial void LogDownloaded(Guid exportId, int accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The last restore was interrupted; removing its files")]
    partial void LogInterrupted();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The restore is complete although its confirmation was lost ({ErrorType})")]
    partial void LogConfirmedLate(string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Export and import are not available: the transfer folder cannot be used ({ErrorType})")]
    partial void LogUnavailable(string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An expired transfer file could not be deleted ({ErrorType})")]
    partial void LogExpiryFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "The {Kind} expired and was deleted")]
    partial void LogExpired(string kind);
}
