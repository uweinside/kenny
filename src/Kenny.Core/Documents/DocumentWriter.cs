using Kenny.Core.Archive;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kenny.Core.Documents;

/// <summary>Files independent archive documents from trusted application workflows.</summary>
public sealed class DocumentWriter(IDbContextFactory<KennyDb> databases, ArchiveBlobStore blobs, TimeProvider time)
{
    /// <summary>Returns the first committed document for a source key without opening any filing inputs.</summary>
    public async Task<Guid?> FindAsync(DocumentDetails.SourceLink source, CancellationToken cancellationToken)
    {
        var lookup = await LookupAsync(source, cancellationToken).ConfigureAwait(false);
        return lookup.State == DocumentSourceState.Filed ? lookup.DocumentId : null;
    }

    /// <summary>Returns whether a source is missing, filed or permanently removed by a garbage collection.</summary>
    public async Task<DocumentSourceLookup> LookupAsync(
        DocumentDetails.SourceLink source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(source.Namespace) || source.Namespace.Length > 128
            || string.IsNullOrWhiteSpace(source.ItemId) || source.ItemId.Length > 256 || source.Part < 1)
            throw new ArgumentException("Expected a valid source namespace, item ID and positive part.", nameof(source));
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        if (await FindIdAsync(db, source, cancellationToken).ConfigureAwait(false) is { } id)
            return new(DocumentSourceState.Filed, id);
        return await IsDeletedAsync(db, source, cancellationToken).ConfigureAwait(false)
            ? new(DocumentSourceState.PermanentlyDeleted, null)
            : new(DocumentSourceState.Missing, null);
    }

    /// <summary>
    /// Returns the ID of the first committed filing for this source key without amending it on retry.
    /// After a failure, retry with the same key and fresh streams if the first attempt consumed them.
    /// </summary>
    public async Task<Guid> FileAsync(DocumentFiling filing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filing);
        var source = filing.Source;
        if (string.IsNullOrWhiteSpace(source.Namespace) || source.Namespace.Length > 128
            || string.IsNullOrWhiteSpace(source.ItemId) || source.ItemId.Length > 256 || source.Part < 1)
            throw new ArgumentException("Expected a valid source namespace, item ID and positive part.", nameof(filing));

        var lookup = await LookupAsync(source, cancellationToken).ConfigureAwait(false);
        if (lookup.State == DocumentSourceState.Filed)
            return lookup.DocumentId!.Value; // Filed always carries the document ID.
        if (lookup.State == DocumentSourceState.PermanentlyDeleted)
            throw new DocumentSourcePermanentlyDeletedException();
        await using var db = await databases.CreateDbContextAsync(cancellationToken);

        if (!filing.Assets.Any(asset => asset.Kind == DocumentAssetKind.Original))
            throw new ArgumentException("A filing requires at least one original.", nameof(filing));
        if ((filing.ReviewedBy is null) != (filing.ReviewedAt is null)
            || filing.ReviewedBy is not null && string.IsNullOrWhiteSpace(filing.ReviewedBy))
            throw new ArgumentException("A filing review requires a reviewer and time.", nameof(filing));

        var document = new Document
        {
            OwnerId = filing.OwnerId,
            HouseholdVisible = filing.HouseholdVisible,
            Source = source.Namespace,
            SourceItemId = source.ItemId,
            SourcePart = source.Part,
            Title = filing.Title,
            Summary = filing.Summary,
            SourceMetadataJson = filing.SourceMetadataJson,
            DocumentDate = filing.DocumentDate,
            CorrespondentId = filing.CorrespondentId,
            TypeId = filing.TypeId,
            FiledAt = time.GetUtcNow(),
            ReviewedBy = filing.ReviewedBy,
            ReviewedAt = filing.ReviewedAt,
        };
        foreach (var input in filing.Pages)
        {
            var page = new DocumentPage { Number = input.Number, SourceNumber = input.SourceNumber };
            foreach (var text in input.Texts)
                page.Texts.Add(new DocumentPageText { Engine = text.Engine, Text = text.Text });
            document.Pages.Add(page);
        }
        foreach (var jobId in filing.JobIds)
            document.Jobs.Add(new DocumentJob { JobId = jobId });
        foreach (var evidence in filing.ReviewChecks)
            document.ReviewEvidence.Add(new DocumentReviewEvidence
            {
                Target = evidence.Target,
                TargetName = evidence.TargetName,
                Value = evidence.Value,
                Quote = evidence.Quote,
                EvidenceGrade = evidence.EvidenceGrade,
                Grade = evidence.Grade,
                Reason = evidence.Reason,
            });

        var pages = document.Pages.ToDictionary(p => p.Number);
        foreach (var input in filing.Assets)
        {
            var sha256 = input.Kind switch
            {
                DocumentAssetKind.Original => await blobs.StoreOriginalAsync(input.Content, cancellationToken),
                DocumentAssetKind.ArchivePdf or DocumentAssetKind.Preview =>
                    await blobs.StoreDerivativeAsync(input.Content, cancellationToken),
                _ => throw new ArgumentException("Unsupported archive asset kind.", nameof(filing)),
            };
            var asset = new DocumentAsset { Kind = input.Kind, Sha256 = sha256, MediaType = input.MediaType };
            foreach (var mapping in input.Pages)
            {
                if (!pages.TryGetValue(mapping.DocumentPageNumber, out var page))
                    throw new ArgumentException("An asset maps to a page outside the filing.", nameof(filing));
                asset.Pages.Add(new DocumentAssetPage { Page = page, Number = mapping.Number });
            }
            document.Assets.Add(asset);
        }

        try
        {
            // Every referenced blob is already published. A rollback must not delete shared blobs.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (await IsDeletedAsync(db, source, cancellationToken).ConfigureAwait(false))
                throw new DocumentSourcePermanentlyDeletedException();
            await AddVocabularyAsync(db, document, filing, cancellationToken);
            db.Documents.Add(document);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (document.Assets.Where(a => a.Kind == DocumentAssetKind.Preview).OrderBy(a => a.Id).FirstOrDefault() is { } preview)
                blobs.NotifyPreviewFiled(preview.Id, preview.Sha256);
            return document.Id;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: DocumentModel.SourceKeyIndex,
        })
        {
            // The losing transaction has rolled back. Only the source index race is a successful replay.
            if (await FindIdAsync(db, source, cancellationToken) is { } winner)
                return winner;
            throw;
        }
    }

    static Task<Guid?> FindIdAsync(KennyDb db, DocumentDetails.SourceLink source, CancellationToken cancellationToken) =>
        db.Documents.Where(d => d.Source == source.Namespace && d.SourceItemId == source.ItemId && d.SourcePart == source.Part)
            .Select(d => (Guid?)d.Id).SingleOrDefaultAsync(cancellationToken);

    internal static Task<bool> IsDeletedAsync(
        KennyDb db, DocumentDetails.SourceLink source, CancellationToken cancellationToken) =>
        db.DeletedDocumentSources.AnyAsync(t => t.Source == source.Namespace
            && t.SourceItemId == source.ItemId && t.SourcePart == source.Part, cancellationToken);

    static async Task AddVocabularyAsync(KennyDb db, Document document, DocumentFiling filing, CancellationToken cancellationToken)
    {
        if (filing.TagIds.Count > 0)
        {
            var tags = await db.Set<DocumentTag>().Where(t => filing.TagIds.Contains(t.Id)).ToListAsync(cancellationToken);
            if (tags.Count != filing.TagIds.Count)
                throw new ArgumentException("Filing tags must be distinct and already exist.", nameof(filing));
            foreach (var tag in tags)
                document.Tags.Add(tag);
        }
        if (filing.Fields.Count > 0)
        {
            var ids = filing.Fields.Select(f => f.FieldId).ToArray();
            var definitions = await db.Set<DocumentField>().Where(f => ids.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, cancellationToken);
            if (definitions.Count != ids.Length)
                throw new ArgumentException("Filing fields must be distinct and already exist.", nameof(filing));
            foreach (var field in filing.Fields)
            {
                var definition = definitions[field.FieldId];
                document.Fields.Add(new DocumentFieldValue
                {
                    Field = definition,
                    Kind = definition.Kind,
                    Text = field.Text,
                    Date = field.Date,
                    WholeNumber = field.WholeNumber,
                    Number = field.Number,
                    Boolean = field.Boolean,
                    Currency = field.Currency,
                });
            }
        }
    }
}
