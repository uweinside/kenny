using Kenny.Core.Ai;
using Kenny.Core.Maintenance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Core.Documents;

/// <summary>Keeps document embeddings current without delaying startup, filing or review.</summary>
public sealed partial class DocumentEmbeddingWarmer(
    DocumentEmbeddingIndex index,
    TimeProvider time,
    OperationGate operationGate,
    ILogger<DocumentEmbeddingWarmer> logger) : BackgroundService
{
    const int BatchSize = 25;
    static readonly TimeSpan s_interval = TimeSpan.FromMinutes(1);
    static readonly TimeSpan s_firstDelay = TimeSpan.FromMinutes(5);
    static readonly TimeSpan s_maxDelay = TimeSpan.FromHours(24);
    readonly Dictionary<Guid, (DateTimeOffset RetryAt, TimeSpan Delay)> _deferred = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is NpgsqlException or DbUpdateException or HttpRequestException)
            {
                LogSweepFailed(logger, exception.GetType().Name);
            }
            await Task.Delay(s_interval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Indexes pending documents, deferring individual rejections and stopping when generation is unavailable.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var indexed = 0;
        Guid? after = null;
        var started = time.GetUtcNow();
        while (true)
        {
            var deferred = _deferred.Where(item => item.Value.RetryAt > started).Select(item => item.Key).ToArray();
            IReadOnlyList<Guid> pending;
            using (var query = await operationGate.EnterBackgroundAsync(cancellationToken).ConfigureAwait(false))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, query.CancellationToken))
            {
                try
                {
                    pending = await index.PendingAsync(BatchSize, deferred, after, linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (query.CancellationToken.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested)
                {
                    after = null;
                    continue;
                }
            }

            var interrupted = false;
            foreach (var id in pending)
            {
                using var operation = await operationGate.EnterBackgroundAsync(cancellationToken).ConfigureAwait(false);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.CancellationToken);
                (int Count, EmbeddingFailure? Failure) result;
                try
                {
                    result = await index.IndexAsync(id, linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested)
                {
                    interrupted = true;
                    break;
                }
                if (result.Failure == EmbeddingFailure.Unavailable)
                    return indexed;
                if (result.Failure == EmbeddingFailure.Rejected)
                {
                    var delay = _deferred.TryGetValue(id, out var previous)
                        ? TimeSpan.FromTicks(Math.Min(previous.Delay.Ticks * 2, s_maxDelay.Ticks)) : s_firstDelay;
                    _deferred[id] = (time.GetUtcNow() + delay, delay);
                    LogDocumentDeferred(logger, id, delay.TotalMinutes);
                }
                else
                {
                    _deferred.Remove(id);
                    if (result.Count > 0)
                        indexed++;
                }
            }
            if (interrupted)
            {
                after = null;
                continue;
            }
            if (pending.Count < BatchSize)
                return indexed;
            after = pending[^1];
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Document embedding indexing was interrupted ({ErrorType}); it will retry")]
    static partial void LogSweepFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Document {DocumentId}: embeddings rejected; retry in {Minutes} minutes")]
    static partial void LogDocumentDeferred(ILogger logger, Guid documentId, double minutes);
}
