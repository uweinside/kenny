using System.Xml;
using Kenny.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Escl;

/// <summary>
/// Runs one eSCL scan job from the status check to the last page (docs/design.md, "Scan flow" and "Error cases").
/// Expected failures come back as a <see cref="ScanProblem"/>; pages already received stay with the caller.
/// </summary>
public sealed partial class ScanOperation(TimeProvider time, ScanTimings timings, ILogger<ScanOperation> logger)
{
    /// <summary>Scans and hands every page to <paramref name="onPage"/> as soon as it arrives, so it can be stored at once.</summary>
    public async Task<ScanOutcome> RunAsync(EsclClient client, ScanRequest request, Func<NextDocument, CancellationToken, Task> onPage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onPage);
        LogScanStarted(request.Source, request.Duplex, request.Color, request.Resolution);
        var pages = 0;
        Uri? job = null;
        try
        {
            if (await WaitUntilReadyAsync(client, request, cancellationToken).ConfigureAwait(false) is { } notReady)
                return new ScanOutcome(0, notReady);

            var start = await StartAsync(client, request, cancellationToken).ConfigureAwait(false);
            if (start.Job is null)
                return new ScanOutcome(0, start.Problem == ScanStartProblem.Busy ? ScanProblem.Busy : ScanProblem.Refused);
            job = start.Job;

            var lastProgress = time.GetUtcNow();
            var wait = timings.PagePollInitial;
            while (true)
            {
                var next = await client.NextDocumentAsync(job, cancellationToken).ConfigureAwait(false);
                switch (next.Kind)
                {
                    case NextDocumentKind.Page:
                        await onPage(next, cancellationToken).ConfigureAwait(false);
                        pages++;
                        LogPageCommitted(pages);
                        lastProgress = time.GetUtcNow();
                        wait = timings.PagePollInitial;
                        break;
                    case NextDocumentKind.NotReady:
                        if (time.GetUtcNow() - lastProgress >= timings.StallTimeout)
                        {
                            await CancelQuietlyAsync(client, job).ConfigureAwait(false);
                            return new ScanOutcome(pages, ScanProblem.PageTimeout);
                        }
                        await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
                        wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, timings.PagePollMax.Ticks));
                        break;
                    case NextDocumentKind.Done:
                        if (pages > 0)
                            return new ScanOutcome(pages, null);
                        return new ScanOutcome(0, request.Source == InputSource.Feeder ? ScanProblem.FeederEmpty : ScanProblem.NoPage);
                    case NextDocumentKind.Gone:
                        return new ScanOutcome(pages, await JamOrAbortedAsync(client, cancellationToken).ConfigureAwait(false));
                    default:
                        LogUnexpected(next.StatusCode);
                        await CancelQuietlyAsync(client, job).ConfigureAwait(false);
                        return new ScanOutcome(pages, ScanProblem.InvalidResponse);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (job is not null)
                await CancelQuietlyAsync(client, job).ConfigureAwait(false);
            return new ScanOutcome(pages, ScanProblem.Cancelled);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            LogUnreachable(ex.GetType().Name);
            if (job is not null)
                await CancelQuietlyAsync(client, job).ConfigureAwait(false);
            return new ScanOutcome(pages, ScanProblem.Unreachable);
        }
        catch (Exception ex) when (ex is XmlException or FormatException)
        {
            LogInvalid(ex.GetType().Name);
            if (job is not null)
                await CancelQuietlyAsync(client, job).ConfigureAwait(false);
            return new ScanOutcome(pages, ScanProblem.InvalidResponse);
        }
    }

    // The HP still reports Processing for a moment after a job, so page by page waits for Idle.
    async Task<ScanProblem?> WaitUntilReadyAsync(EsclClient client, ScanRequest request, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + timings.BusyWait;
        while (true)
        {
            var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (request.Source == InputSource.Feeder)
            {
                switch (status.Adf)
                {
                    case AdfState.Empty: return ScanProblem.FeederEmpty;
                    case AdfState.Jam: return ScanProblem.PaperJam;
                    case AdfState.DoorOpen: return ScanProblem.DoorOpen;
                }
            }
            if (status.State == ScannerState.Idle)
                return null;
            if (time.GetUtcNow() >= deadline)
                return status.State == ScannerState.Processing ? ScanProblem.Busy : ScanProblem.NotReady;
            await Task.Delay(timings.BusyPoll, time, cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<ScanStart> StartAsync(EsclClient client, ScanRequest request, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + timings.BusyWait;
        while (true)
        {
            var start = await client.StartJobAsync(request, cancellationToken).ConfigureAwait(false);
            if (start.Problem != ScanStartProblem.Busy || time.GetUtcNow() >= deadline)
            {
                if (start.Problem is { } problem)
                    LogRefused(problem, start.StatusCode);
                return start;
            }
            await Task.Delay(timings.BusyPoll, time, cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<ScanProblem> JamOrAbortedAsync(EsclClient client, CancellationToken cancellationToken)
    {
        try
        {
            var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            return status.Adf == AdfState.Jam ? ScanProblem.PaperJam : ScanProblem.Aborted;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or XmlException or FormatException)
        {
            LogUnreachable(ex.GetType().Name);
            return ScanProblem.Aborted;
        }
    }

    // Runs after the caller's token may already be cancelled, so it has its own short deadline.
    async Task CancelQuietlyAsync(EsclClient client, Uri job)
    {
        try
        {
            if (!await client.CancelJobAsync(job, CancellationToken.None).ConfigureAwait(false))
                LogCancelRefused();
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            LogCancelFailed(ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scanner did not answer: {Error}")]
    partial void LogUnreachable(string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scanner sent an unreadable answer: {Error}")]
    partial void LogInvalid(string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scanner refused the job: {Problem}, HTTP status {StatusCode}")]
    partial void LogRefused(ScanStartProblem problem, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unexpected HTTP status {StatusCode} on NextDocument")]
    partial void LogUnexpected(int statusCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scanner did not accept the cancellation; the job had probably ended")]
    partial void LogCancelRefused();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cancelling the scan job failed: {Error}")]
    partial void LogCancelFailed(string error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "eSCL scan started: source {Source}, duplex {Duplex}, color {Color}, resolution {Resolution}")]
    partial void LogScanStarted(InputSource source, bool duplex, ColorMode color, int resolution);

    [LoggerMessage(Level = LogLevel.Debug, Message = "eSCL page {PageNumber} committed")]
    partial void LogPageCommitted(int pageNumber);
}
