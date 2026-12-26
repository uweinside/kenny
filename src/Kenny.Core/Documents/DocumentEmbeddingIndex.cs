using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pgvector;

namespace Kenny.Core.Documents;

/// <summary>Rebuilds one visible document's embedding sources outside the scan and review critical path.</summary>
public sealed partial class DocumentEmbeddingIndex(
    IDbContextFactory<KennyDb> databases,
    AiTaskEmbeddings embeddings,
    TimeProvider time,
    ILogger<DocumentEmbeddingIndex>? logger = null)
{
    const int RequestCharacterLimit = 16_000;
    // PostgreSQL's default whitespace set differs from string.IsNullOrWhiteSpace.
    static readonly char[] s_whitespace = Enumerable.Range(char.MinValue, char.MaxValue + 1)
        .Select(value => (char)value).Where(char.IsWhiteSpace).ToArray();

    /// <summary>Replaces all vectors for a visible document, or leaves existing vectors untouched on failure.</summary>
    public async Task<int> IndexAsync(Guid documentId, SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (documentId == Guid.Empty)
            throw new ArgumentException("The document ID is empty.", nameof(documentId));
        if (caller is null)
            return 0;
        var result = await IndexAsync(documentId, db => DocumentReader.VisibleTo(db, caller), cancellationToken).ConfigureAwait(false);
        return result.Count;
    }

    /// <summary>Indexes a document outside the trash for the background warmer, which acts for no account.</summary>
    internal Task<(int Count, EmbeddingFailure? Failure)> IndexAsync(Guid documentId, CancellationToken cancellationToken) =>
        IndexAsync(documentId, db => db.Documents.Where(d => d.TrashedAt == null), cancellationToken);

    /// <summary>
    /// Returns documents outside the trash whose current-model vectors are missing or older than the metadata revision,
    /// so the warmer also covers new filings, imports, corrections and a changed model.
    /// </summary>
    public Task<IReadOnlyList<Guid>> PendingAsync(int limit, CancellationToken cancellationToken) =>
        PendingAsync(limit, [], null, cancellationToken);

    internal async Task<IReadOnlyList<Guid>> PendingAsync(
        int limit, Guid[] deferred, Guid? after, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var model = embeddings.Model;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var pending = db.Documents.AsNoTracking()
            .Where(d => d.TrashedAt == null
                && (!db.DocumentEmbeddings.Any(e => e.DocumentId == d.Id && e.Model == model
                        && e.PageId == null && e.DocumentRevision == d.Revision)
                    || d.Pages.SelectMany(p => p.Texts).Count(t => t.Text.Trim(s_whitespace) != "")
                        != db.DocumentEmbeddings.Count(e => e.DocumentId == d.Id && e.Model == model && e.PageId != null)));
        if (deferred.Length > 0)
            pending = pending.Where(d => !deferred.Contains(d.Id));
        if (after is Guid cursor)
            pending = pending.Where(d => d.Id.CompareTo(cursor) > 0);
        return await pending
            .OrderBy(d => d.Id).Select(d => d.Id).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task<(int Count, EmbeddingFailure? Failure)> IndexAsync(
        Guid documentId, Func<KennyDb, IQueryable<Document>> scope, CancellationToken cancellationToken)
    {
        if (documentId == Guid.Empty)
            throw new ArgumentException("The document ID is empty.", nameof(documentId));

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var document = await scope(db).AsNoTracking()
            .Include(d => d.Pages).ThenInclude(p => p.Texts)
            .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken).ConfigureAwait(false);
        if (document is null)
            return (0, null);

        var sources = new List<Source>
        {
            new("metadata", null, null, document.Title + "\n" + document.Summary),
        };
        sources.AddRange(document.Pages.SelectMany(page => page.Texts
            .Where(text => !string.IsNullOrWhiteSpace(text.Text))
            .Select(text => new Source($"page/{page.Id:N}/{text.Engine}", page.Id, text.Engine, text.Text))));
        var model = embeddings.Model;
        var vectors = new List<ReadOnlyMemory<float>>(sources.Count);
        var taskSource = AiTaskSource.ForDocument(document.Id);
        foreach (var batch in Batches(document.Id, sources))
        {
            var result = await embeddings.GenerateAsync(batch, taskSource, cancellationToken).ConfigureAwait(false);
            if (result.Failure is not null)
            {
                var stillVisible = await scope(db).AnyAsync(d => d.Id == documentId, cancellationToken).ConfigureAwait(false);
                return (0, stillVisible ? result.Failure : null);
            }
            vectors.AddRange(result.Vectors);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Do not write vectors for a document trashed, removed or revised while the provider was working.
        var current = await db.Documents.FromSql(
                $"SELECT * FROM documents WHERE id = {documentId} AND trashed_at IS NULL AND revision = {document.Revision} FOR UPDATE")
            .AnyAsync(cancellationToken).ConfigureAwait(false);
        if (!current)
            return (0, null);
        await db.DocumentEmbeddings.Where(e => e.DocumentId == documentId && e.Model == model)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            db.DocumentEmbeddings.Add(new DocumentEmbedding
            {
                DocumentId = documentId,
                PageId = source.PageId,
                Engine = source.Engine,
                SourceId = source.Id,
                Model = model,
                DocumentRevision = document.Revision,
                Vector = new Vector(vectors[index].ToArray()),
                IndexedAt = now,
            });
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (sources.Count, null);
    }

    IEnumerable<List<string>> Batches(Guid documentId, IEnumerable<Source> sources)
    {
        var batch = new List<string>();
        var length = 0;
        foreach (var source in sources)
        {
            var text = source.Text;
            if (text.Length > RequestCharacterLimit)
            {
                var cut = char.IsSurrogatePair(text, RequestCharacterLimit - 1)
                    ? RequestCharacterLimit - 1 : RequestCharacterLimit;
                LogSourceCut(logger ?? NullLogger<DocumentEmbeddingIndex>.Instance, documentId, text.Length, cut);
                text = text[..cut];
            }
            if (length + text.Length > RequestCharacterLimit)
            {
                yield return batch;
                batch = [];
                length = 0;
            }
            batch.Add(text);
            length += text.Length;
        }
        if (batch.Count > 0)
            yield return batch;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Document {DocumentId}: embedding source cut from {OriginalCount} to {SentCount} characters")]
    static partial void LogSourceCut(ILogger logger, Guid documentId, int originalCount, int sentCount);

    sealed record Source(string Id, Guid? PageId, PageTextEngine? Engine, string Text);
}
