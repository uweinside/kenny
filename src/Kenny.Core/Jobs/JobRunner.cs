using System.Collections.Concurrent;
using System.Data.Common;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Maintenance;
using Kenny.Core.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Jobs;

/// <summary>
/// Runs jobs on the server, independent of any browser circuit (docs/design.md, "Architecture").
/// Each scanner runs one scan at a time; each job has at most one running scan or processing run, which <see cref="CancelAsync"/> stops.
/// Processing (enhancement, OCR) runs one job at a time, because it is heavy on the NAS's CPU.
/// On start it recovers jobs that a restart interrupted and deletes abandoned ones after the retention period.
/// </summary>
public sealed partial class JobRunner(
    JobStore store,
    JobFolders folders,
    EsclClientFactory clients,
    ScanOperation scans,
    JobProcessor processor,
    ReviewDrafts drafts,
    ReviewDocumentFiler filer,
    ScanTimings timings,
    IOptionsMonitor<KennyOptions> options,
    OperationGate operationGate,
    ArchiveContextStore archiveContext,
    ScannerSettingsGate scannerSettingsGate,
    TimeProvider time,
    ILogger<JobRunner> logger) : IHostedService, IDisposable
{
    static readonly TimeSpan RetentionCheck = TimeSpan.FromHours(6);
    readonly object _lifecycle = new();

    readonly ConcurrentDictionary<string, RunningWork> _running = new();
    readonly ConcurrentDictionary<string, RunningWork> _tagging = new();
    readonly SemaphoreSlim _processing = new(1, 1);
    readonly ConcurrentDictionary<string, SemaphoreSlim> _scannerLocks = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource _stopping = new();
    Task _retention = Task.CompletedTask;
    bool _disposed;

    /// <summary>Persists a fully prepared PDF intake job and starts its existing processing pipeline.</summary>
    public async Task<Job> EnqueuePdfAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await archiveContext.InitializeAfterResetAsync(cancellationToken).ConfigureAwait(false);
        var queued = await store.AddPdfAsync(job, cancellationToken).ConfigureAwait(false);
        StartProcessing(queued.Id);
        return queued;
    }

    /// <summary>Creates a job for <paramref name="user"/> and starts its first scan.</summary>
    public async Task<JobStart> StartAsync(string user, string scannerName, string presetId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await archiveContext.InitializeAfterResetAsync(cancellationToken).ConfigureAwait(false);
        LogStartingCapture(scannerName, presetId);
        Job job;
        await scannerSettingsGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = options.CurrentValue;
            var scanner = settings.Scanners.FirstOrDefault(s => string.Equals(s.Name, scannerName, StringComparison.OrdinalIgnoreCase));
            if (scanner is null)
            {
                LogUnknownCaptureScanner(scannerName);
                return new JobStart(null, JobCommandResult.UnknownScanner);
            }
            var preset = settings.Presets.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
            if (preset is null)
            {
                LogUnknownCapturePreset(presetId);
                return new JobStart(null, JobCommandResult.UnknownPreset);
            }

            var now = time.GetUtcNow();
            job = new Job
            {
                Id = JobFolders.NewId(),
                User = user,
                Scanner = scanner.Name,
                Preset = preset.Id,
                Mode = preset.Mode,
                State = JobState.Scanning,
                Created = now,
                Updated = now,
            };
            folders.Create(job.Id);
            await store.AddCaptureAsync(job, cancellationToken).ConfigureAwait(false);
            LogCreated(job.Id, scanner.Name, preset.Id);
        }
        finally
        {
            scannerSettingsGate.Semaphore.Release();
        }
        return new JobStart(job.Id, await ScanAsync(job.Id, ScanAction.Next, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Starts a scan of a job in the background. The job's row shows its progress and outcome.</summary>
    public async Task<JobCommandResult> ScanAsync(string jobId, ScanAction action, CancellationToken cancellationToken)
    {
        LogScanRequested(action, jobId);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Scanning)
            return JobCommandResult.WrongState;
        if (job.Scanning)
            return JobCommandResult.ScanRunning;
        if (action == ScanAction.Rescan && (job.Mode != ScanMode.PageByPage || folders.Pages(jobId).Count == 0))
            return JobCommandResult.NothingToRescan;
        var settings = options.CurrentValue;
        var scanner = settings.Scanners.FirstOrDefault(s => string.Equals(s.Name, job.Scanner, StringComparison.OrdinalIgnoreCase));
        if (scanner is null)
            return JobCommandResult.UnknownScanner;
        var preset = settings.Presets.FirstOrDefault(p => string.Equals(p.Id, job.Preset, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            return JobCommandResult.UnknownPreset;

        var operation = await operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        var run = new RunningWork(CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token), operation);
        if (!_running.TryAdd(jobId, run))
        {
            run.Dispose();
            return JobCommandResult.ScanRunning;
        }
        try
        {
            var started = await store.UpdateIfAsync(jobId, j =>
            {
                if (j.State != JobState.Scanning || j.Scanning)
                    return false;
                j.Scanning = true;
                j.ScanProblem = null;
                return true;
            }, cancellationToken).ConfigureAwait(false);
            if (started is null)
            {
                _running.TryRemove(jobId, out _);
                run.Dispose();
                return JobCommandResult.WrongState;
            }
        }
        catch
        {
            _running.TryRemove(jobId, out _);
            run.Dispose();
            throw;
        }
        run.Task = Task.Run(() => RunScanAsync(job, scanner, preset, action, run.Cancellation.Token), CancellationToken.None);
        return JobCommandResult.Accepted;
    }

    /// <summary>Ends scanning; the job moves on to processing.</summary>
    public async Task<JobCommandResult> FinishScanningAsync(string jobId, CancellationToken cancellationToken)
    {
        LogFinishScanning(jobId);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Scanning)
            return JobCommandResult.WrongState;
        if (job.Scanning || _running.ContainsKey(jobId))
            return JobCommandResult.ScanRunning;
        var pages = folders.Pages(jobId).Count;
        if (pages == 0)
            return JobCommandResult.NoPages;
        var updated = await store.UpdateIfAsync(jobId, j =>
        {
            if (j.State != JobState.Scanning || j.Scanning || _running.ContainsKey(jobId))
                return false;
            QueueCapturedJob(j, pages);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        if (updated is null)
            return JobCommandResult.WrongState;
        LogFinished(jobId, pages);
        StartProcessing(jobId);
        return JobCommandResult.Accepted;
    }

    /// <summary>Runs processing again for a failed job, from the scanned pages.</summary>
    public async Task<JobCommandResult> ProcessAgainAsync(string jobId, CancellationToken cancellationToken)
    {
        LogProcessAgain(jobId);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Failed || _running.ContainsKey(jobId))
            return JobCommandResult.WrongState;
        var updated = await store.UpdateIfAsync(jobId, j =>
        {
            if (j.State != JobState.Failed || _running.ContainsKey(jobId))
                return false;
            folders.DeleteProcessingFiles(jobId, preserveIntake: job.Source == JobSource.Pdf);
            j.State = JobState.Processing;
            j.Step = ProcessingStep.Waiting;
            j.ProcessingProblem = null;
            j.MistralProblem = null;
            j.TextSource = null;
            j.AnalysisProblem = null;
            j.PromptVersion = null;
            return true;
        }, cancellationToken).ConfigureAwait(false);
        if (updated is null)
            return JobCommandResult.WrongState;
        StartProcessing(jobId);
        return JobCommandResult.Accepted;
    }

    /// <summary>
    /// Accepts a reviewed job (docs/design.md, "Review screen"): it files the archive document, then becomes
    /// <see cref="JobState.Done"/> with the reviewer, time and document ID. A filing failure keeps the review recoverable.
    /// </summary>
    public async Task<JobCommandResult> AcceptAsync(string jobId, string reviewer, CancellationToken cancellationToken)
    {
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Review || _running.ContainsKey(jobId))
            return JobCommandResult.WrongState;
        var draft = await drafts.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return draft is null
            ? JobCommandResult.InvalidDraft
            : await AcceptAsync(jobId, reviewer, draft.Revision, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts only the draft revision the review browser loaded and validated.</summary>
    public async Task<JobCommandResult> AcceptAsync(
        string jobId,
        string reviewer,
        int expectedRevision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reviewer);
        LogAcceptanceRequested(jobId, expectedRevision);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Review || _running.ContainsKey(jobId))
            return JobCommandResult.WrongState;
        return await drafts.AcceptIfCurrentAsync(jobId, expectedRevision, async draft =>
        {
            var now = time.GetUtcNow();
            try
            {
                var filing = await filer.FileAsync(job, draft, reviewer, now, cancellationToken).ConfigureAwait(false);
                var accepted = await store.UpdateIfAsync(jobId, j =>
                {
                    if (j.State != JobState.Review || _running.ContainsKey(jobId))
                        return false;
                    j.State = JobState.Done;
                    j.ReviewedBy = filing.ReviewedBy;
                    j.Reviewed = filing.ReviewedAt;
                    j.DocumentId = filing.DocumentId;
                    return true;
                }, cancellationToken).ConfigureAwait(false);
                if (accepted is null)
                    return JobCommandResult.WrongState;
                LogAccepted(jobId, accepted.Pages);
                return JobCommandResult.Accepted;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or DbUpdateException)
            {
                LogFilingFailed(jobId, ex.GetType().Name);
                return JobCommandResult.FilingFailed;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the AI step again on a job in review (paid); the OCR results are kept, the draft starts over.</summary>
    public async Task<JobCommandResult> AnalyseAgainAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Review || _running.ContainsKey(jobId) || IsTagging(jobId))
            return JobCommandResult.WrongState;
        var updated = await drafts.WithDraftGateAsync(jobId, () => store.UpdateIfAsync(jobId, j =>
        {
            if (j.State != JobState.Review || _running.ContainsKey(jobId))
                return false;
            folders.Remove(jobId, JobFolders.AiReply);
            folders.Remove(jobId, JobFolders.AiTagReply);
            j.TagProblem = null;
            folders.Remove(jobId, JobFolders.ReviewDraft);
            j.State = JobState.Processing;
            j.Step = ProcessingStep.Waiting;
            j.AnalysisProblem = null;
            j.PromptVersion = null;
            return true;
        }, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (updated is null)
            return JobCommandResult.WrongState;
        StartProcessing(jobId);
        return JobCommandResult.Accepted;
    }

    /// <summary>True while <see cref="SuggestTagsAgainAsync"/> is at work on the job.</summary>
    public bool IsTagging(string jobId) => _tagging.ContainsKey(jobId);

    /// <summary>
    /// Runs only the tagging of a job in review again (paid), in the background. The draft is not touched: the review
    /// takes in what the run proposes.
    /// </summary>
    public async Task<JobCommandResult> SuggestTagsAgainAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State != JobState.Review || _running.ContainsKey(jobId) || !folders.Exists(jobId, JobFolders.AiReply)
            || operationGate.TryEnter() is not { } operation)
            return JobCommandResult.WrongState;
        var run = new RunningWork(CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token), operation);
        if (!_tagging.TryAdd(jobId, run))
        {
            run.Dispose();
            return JobCommandResult.WrongState;
        }
        run.Task = Task.Run(() => RunTaggingAsync(jobId, run.Cancellation.Token), CancellationToken.None);
        return JobCommandResult.Accepted;
    }

    async Task RunTaggingAsync(string jobId, CancellationToken cancellationToken)
    {
        // Lets the caller store the task before it can end.
        await Task.Yield();
        try
        {
            try
            {
                await processor.RetagAsync(jobId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The job was discarded, or Kenny is stopping.
            }
            catch (Exception ex)
            {
                LogTaggingError(jobId, ex.GetType().Name);
                await store.UpdateAsync(jobId, j => j.TagProblem = AnalysisProblem.Unreachable, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _tagging.TryRemove(jobId, out var run);
            try
            {
                // Tells open reviews that the run is over.
                await store.UpdateAsync(jobId, _ => { }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogTaggingError(jobId, ex.GetType().Name);
            }
            run?.Dispose();
        }
    }

    void StartProcessing(string jobId)
    {
        var operation = operationGate.TryEnter()
            ?? throw new InvalidOperationException("Processing cannot start during maintenance.");
        var run = new RunningWork(CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token), operation);
        if (!_running.TryAdd(jobId, run))
        {
            run.Dispose();
            return;
        }
        run.Task = Task.Run(() => RunProcessingAsync(jobId, run.Cancellation.Token), CancellationToken.None);
    }

    async Task RunProcessingAsync(string jobId, CancellationToken cancellationToken)
    {
        try
        {
            await _processing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await processor.ProcessAsync(jobId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _processing.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled by the user or by a stop of kenny; a stop resumes the job at the next start.
        }
        catch (Exception ex)
        {
            LogProcessingError(jobId, ex.GetType().Name);
        }
        finally
        {
            if (_running.TryRemove(jobId, out var run))
                run.Dispose();
        }
    }

    /// <summary>Discards a job: stops its scan (the eSCL job is cancelled too) and deletes its folder.</summary>
    public async Task<JobCommandResult> CancelAsync(string jobId, CancellationToken cancellationToken)
    {
        LogCancellationRequested(jobId);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return JobCommandResult.NotFound;
        if (job.State is JobState.Done or JobState.Cancelled)
            return JobCommandResult.WrongState;
        if (_running.TryGetValue(jobId, out var run))
        {
            await run.Cancellation.CancelAsync().ConfigureAwait(false);
            await run.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (_tagging.TryGetValue(jobId, out var tagging))
        {
            await tagging.Cancellation.CancelAsync().ConfigureAwait(false);
            await tagging.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        return await drafts.WithDraftGateAsync(jobId, async () =>
        {
            var cancelled = await store.UpdateIfAsync(jobId, j =>
            {
                if (j.State is JobState.Done or JobState.Cancelled)
                    return false;
                j.State = JobState.Cancelled;
                j.Scanning = false;
                return true;
            }, cancellationToken).ConfigureAwait(false);
            if (cancelled is null)
                return JobCommandResult.WrongState;
            folders.Delete(jobId);
            LogCancelled(jobId, cancelled.Pages);
            return JobCommandResult.Accepted;
        }, cancellationToken).ConfigureAwait(false);
    }

    async Task RunScanAsync(Job job, ScannerOptions scanner, PresetOptions preset, ScanAction action, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        ScanOutcome outcome;
        try
        {
            outcome = await ScanWithScannerLockAsync(job, scanner, preset, action, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = new ScanOutcome(0, ScanProblem.Cancelled);
        }
        catch (Exception ex)
        {
            // The scan runs detached from any request, so this is the last place to record the failure.
            LogScanError(job.Id, ex.GetType().Name);
            outcome = new ScanOutcome(0, ScanProblem.Error);
        }

        // A stop of kenny is not the user's cancel: the job stays open and says it was interrupted.
        var problem = outcome.Problem == ScanProblem.Cancelled && _stopping.IsCancellationRequested ? ScanProblem.Interrupted : outcome.Problem;
        var queued = false;
        var released = false;
        try
        {
            var pages = folders.Pages(job.Id).Count;
            // A clean feeder batch is a whole document. A partial batch stays open for recovery.
            var complete = job.Mode is ScanMode.Simplex or ScanMode.Duplex && problem is null && outcome.Pages > 0;
            var updated = await store.UpdateIfAsync(job.Id, j =>
            {
                j.Scanning = false;
                j.ScanProblem = problem;
                j.Pages = pages;
                if (complete)
                    QueueCapturedJob(j, pages);
                return true;
            }, () =>
            {
                // Publish manual controls only after the old run is no longer blocking them.
                if (!complete)
                {
                    ReleaseWork(job.Id);
                    released = true;
                }
            }, CancellationToken.None).ConfigureAwait(false);
            queued = updated is { State: JobState.Processing };
            if (queued)
                LogFinished(job.Id, pages);
        }
        catch (Exception ex)
        {
            LogScanError(job.Id, ex.GetType().Name);
        }
        finally
        {
            if (!queued && !released)
                ReleaseWork(job.Id);
        }
        var elapsed = (long)time.GetElapsedTime(started).TotalMilliseconds;
        LogScanEnded(job.Id, scanner.Name, outcome.Pages, problem, elapsed);
        if (queued)
            await RunProcessingAsync(job.Id, cancellationToken).ConfigureAwait(false);
    }

    static void QueueCapturedJob(Job job, int pages)
    {
        job.State = JobState.Processing;
        job.Step = ProcessingStep.Waiting;
        job.Pages = pages;
    }

    void ReleaseWork(string jobId)
    {
        if (_running.TryRemove(jobId, out var run))
            run.Dispose();
    }

    async Task<ScanOutcome> ScanWithScannerLockAsync(Job job, ScannerOptions scanner, PresetOptions preset, ScanAction action, CancellationToken cancellationToken)
    {
        var gate = _scannerLocks.GetOrAdd(scanner.Name, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(timings.BusyWait, cancellationToken).ConfigureAwait(false))
            return new ScanOutcome(0, ScanProblem.Busy);
        try
        {
            var pagesOnDisk = folders.Pages(job.Id).Count;
            var number = action == ScanAction.Rescan ? pagesOnDisk : pagesOnDisk + 1;
            return await scans.RunAsync(clients.Create(scanner), ScanRequest.For(preset), async (page, ct) =>
            {
                var data = page.Data ?? throw new InvalidOperationException("A page without data.");
                await folders.WritePageAsync(job.Id, number, data, page.ContentType, ct).ConfigureAwait(false);
                number++;
                var pages = folders.Pages(job.Id).Count;
                await store.UpdateAsync(job.Id, j => j.Pages = pages, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        folders.EnsureRoot();
        await CleanUpAsync(startup: true, cancellationToken).ConfigureAwait(false);

        foreach (var job in await store.FindAsync(j => j.Scanning, cancellationToken).ConfigureAwait(false))
        {
            var pages = folders.Pages(job.Id).Count;
            await store.UpdateAsync(job.Id, j =>
            {
                j.Scanning = false;
                j.ScanProblem = ScanProblem.Interrupted;
                j.Pages = pages;
            }, cancellationToken).ConfigureAwait(false);
            LogRecovered(job.Id, pages);
        }

        foreach (var job in await store.FindAsync(j => j.State == JobState.Processing, cancellationToken).ConfigureAwait(false))
        {
            LogResumed(job.Id);
            StartProcessing(job.Id);
        }

        _retention = RetentionLoopAsync(_stopping.Token);
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycle)
        {
            if (_disposed)
                return;
            _stopping.Cancel();
        }
        var running = _running.Values.Concat(_tagging.Values).Select(r => r.Task).Append(_retention);
        await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task RetentionLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RetentionCheck, time);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await CleanUpAsync(startup: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // kenny is stopping.
        }
    }

    async Task CleanUpAsync(bool startup, CancellationToken cancellationToken)
    {
        using var operation = await operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        var cutoff = time.GetUtcNow().AddDays(-options.CurrentValue.Jobs.RetentionDays);
        var candidates = await store.FindAsync(j => j.State != JobState.Cancelled
            && (startup || (j.Updated < cutoff && !j.Scanning && j.State != JobState.Processing)), cancellationToken).ConfigureAwait(false);
        foreach (var job in candidates)
        {
            Task<Job?> CleanJobAsync() => store.UpdateIfAsync(job.Id, current =>
            {
                if (current.State != job.State || _running.ContainsKey(job.Id) || IsTagging(job.Id)
                    || (!startup && (current.Scanning || current.Updated >= cutoff)))
                    return false;

                folders.RemoveTemporaryFiles(job.Id);
                if (current.State is JobState.Done or JobState.Processing || current.Updated >= cutoff
                    || folders.HasCapturedWork(job.Id))
                    return false;

                folders.Delete(job.Id);
                current.State = JobState.Cancelled;
                current.Scanning = false;
                current.Pages = 0;
                return true;
            }, cancellationToken);

            try
            {
                var expired = job.State == JobState.Review
                    ? await drafts.WithDraftGateAsync(job.Id, CleanJobAsync, cancellationToken).ConfigureAwait(false)
                    : await CleanJobAsync().ConfigureAwait(false);
                if (expired is not null)
                    LogExpired(job.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogCleanupFailed(job.Id, ex.GetType().Name);
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed)
                return;
            _disposed = true;
            _stopping.Cancel();
            _stopping.Dispose();
            _processing.Dispose();
            foreach (var gate in _scannerLocks.Values)
                gate.Dispose();
        }
    }

    sealed class RunningWork(CancellationTokenSource cancellation, IDisposable operation) : IDisposable
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
        public void Dispose()
        {
            Cancellation.Dispose();
            operation.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: tagging failed unexpectedly ({ErrorType})")]
    partial void LogTaggingError(string jobId, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} created on {Scanner} with preset {Preset}")]
    partial void LogCreated(string jobId, string scanner, string preset);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: scan on {Scanner} ended with {Pages} new pages, problem {Problem}, after {ElapsedMs} ms")]
    partial void LogScanEnded(string jobId, string scanner, int pages, ScanProblem? problem, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: scan failed unexpectedly ({ErrorType})")]
    partial void LogScanError(string jobId, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: scanning finished with {Pages} pages")]
    partial void LogFinished(string jobId, int pages);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} cancelled with {Pages} pages")]
    partial void LogCancelled(string jobId, int pages);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: scan interrupted by a restart, {Pages} pages kept")]
    partial void LogRecovered(string jobId, int pages);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: processing failed unexpectedly ({ErrorType})")]
    partial void LogProcessingError(string jobId, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: accepted, {Pages} pages")]
    partial void LogAccepted(string jobId, int pages);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not file the accepted review for job {JobId} ({Failure})")]
    partial void LogFilingFailed(string jobId, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: processing resumed after a restart")]
    partial void LogResumed(string jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Empty job {JobId} deleted after the retention period")]
    partial void LogExpired(string jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not clean job {JobId}: {ErrorType}")]
    partial void LogCleanupFailed(string jobId, string errorType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Starting capture on scanner {Scanner} with preset {Preset}")]
    partial void LogStartingCapture(string scanner, string preset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Capture refused: scanner {Scanner} is not configured")]
    partial void LogUnknownCaptureScanner(string scanner);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Capture refused: preset {Preset} is not configured")]
    partial void LogUnknownCapturePreset(string preset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Scan action {Action} requested for job {JobId}")]
    partial void LogScanRequested(ScanAction action, string jobId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Finish scanning requested for job {JobId}")]
    partial void LogFinishScanning(string jobId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Processing retry requested for job {JobId}")]
    partial void LogProcessAgain(string jobId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Acceptance requested for job {JobId} at revision {Revision}")]
    partial void LogAcceptanceRequested(string jobId, int revision);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cancellation requested for job {JobId}")]
    partial void LogCancellationRequested(string jobId);
}
