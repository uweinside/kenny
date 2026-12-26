using ImageMagick;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Core.Archive;

/// <summary>Warms research thumbnails without delaying application startup or document filing.</summary>
public sealed partial class ArchiveThumbnailWarmer(
    IDbContextFactory<KennyDb> databases,
    ArchiveBlobStore blobs,
    ArchiveThumbnails thumbnails,
    TimeProvider time,
    OperationGate operationGate,
    ILogger<ArchiveThumbnailWarmer> logger) : BackgroundService
{
    const int BatchSize = 100;
    static readonly TimeSpan s_interval = TimeSpan.FromMinutes(5);
    readonly Func<string, CancellationToken, Task<byte[]>> _generate = thumbnails.GetAsync;

    internal ArchiveThumbnailWarmer(IDbContextFactory<KennyDb> databases, ArchiveBlobStore blobs,
        ArchiveThumbnails thumbnails, TimeProvider time, OperationGate operationGate, ILogger<ArchiveThumbnailWarmer> logger,
        Func<string, CancellationToken, Task<byte[]>> generate)
        : this(databases, blobs, thumbnails, time, operationGate, logger)
    {
        _generate = generate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await SweepAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            while (blobs.TryTakeThumbnail(out var candidate))
            {
                if (!await WarmOneAsync(candidate.AssetId, candidate.Digest, stoppingToken).ConfigureAwait(false))
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            if (blobs.TakeThumbnailRescan())
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(s_interval, time);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stoppingToken);
            try
            {
                await blobs.WaitForThumbnailAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
        }
    }

    async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WarmAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException exception)
        {
            LogSweepFailed(logger, exception.GetType().Name);
        }
    }

    /// <summary>Visits the preview selected for each document outside the trash, creating missing thumbnails.</summary>
    public async Task WarmAsync(CancellationToken cancellationToken)
    {
        Guid? after = null;
        while (true)
        {
            var batch = await ReadBatchAsync(after, cancellationToken).ConfigureAwait(false);
            var interrupted = batch is null;
            if (batch is not null)
            {
                foreach (var item in batch)
                {
                    if (item.Preview is { } preview
                        && !await WarmOneAsync(preview.Id, preview.Sha256, cancellationToken).ConfigureAwait(false))
                    {
                        interrupted = true;
                        break;
                    }
                }
                if (!interrupted)
                {
                    if (batch.Count < BatchSize)
                        return;
                    after = batch[^1].DocumentId;
                    continue;
                }
            }
            after = null;
        }
    }

    async Task<List<PreviewRow>?> ReadBatchAsync(Guid? after, CancellationToken cancellationToken)
    {
        using var operation = await operationGate.EnterBackgroundAsync(cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.CancellationToken);
        try
        {
            await using var db = await databases.CreateDbContextAsync(linked.Token).ConfigureAwait(false);
            var documents = db.Documents.AsNoTracking().Where(d => d.TrashedAt == null);
            if (after is Guid cursor)
                documents = documents.Where(d => d.Id.CompareTo(cursor) > 0);
            var batch = await documents.OrderBy(d => d.Id).Take(BatchSize)
                .Select(d => new PreviewRow(d.Id, d.Assets.Where(a => a.Kind == DocumentAssetKind.Preview).OrderBy(a => a.Id)
                    .Select(a => new Candidate(a.Id, a.Sha256)).FirstOrDefault()))
                .ToListAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return batch;
        }
        catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    async Task<bool> WarmOneAsync(Guid assetId, string digest, CancellationToken cancellationToken)
    {
        using var operation = await operationGate.EnterBackgroundAsync(cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.CancellationToken);
        try
        {
            if (!thumbnails.Exists(digest))
                await _generate(digest, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or MagickException)
        {
            LogThumbnailFailed(logger, assetId, exception.GetType().Name);
        }
        return true;
    }

    sealed record PreviewRow(Guid DocumentId, Candidate? Preview);
    sealed record Candidate(Guid Id, string Sha256);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not warm archive thumbnail for asset {AssetId} ({ErrorType})")]
    static partial void LogThumbnailFailed(ILogger logger, Guid assetId, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive thumbnail warming was interrupted ({ErrorType}); it will retry")]
    static partial void LogSweepFailed(ILogger logger, string errorType);
}
