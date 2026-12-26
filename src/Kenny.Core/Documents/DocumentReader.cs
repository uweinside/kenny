using System.Data;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Paperless;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Documents;

/// <summary>Reads the archive independently of job folders, applying the document access policy in PostgreSQL.</summary>
public sealed class DocumentReader(IDbContextFactory<KennyDb> databases)
{
    /// <summary>Returns only an asset belonging to a document visible to the authenticated session.</summary>
    public async Task<DocumentAssetReference?> GetAssetAsync(
        Guid id, Guid assetId, SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await VisibleTo(db, caller).AsNoTracking()
            .Where(d => d.Id == id)
            .SelectMany(d => d.Assets.Where(a => a.Id == assetId))
            .Select(a => new DocumentAssetReference(a.Id, a.Kind, a.Sha256, a.MediaType))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Returns null for a missing or inaccessible document. The caller must pass the authenticated session,
    /// never an account selected by the requester.
    /// </summary>
    public async Task<DocumentDetails?> GetAsync(Guid id, SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;

        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        // All collections and the access check must see the same snapshot.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var result = await VisibleTo(db, caller).AsNoTracking().AsSplitQuery()
            .Where(d => d.Id == id)
            .Select(d => new DocumentDetails(
                d.Id, d.OwnerId, d.HouseholdVisible,
                new DocumentDetails.SourceLink(d.Source, d.SourceItemId, d.SourcePart),
                d.FiledAt, d.ReviewedBy, d.ReviewedAt, d.Title, d.Summary, d.DocumentDate,
                d.Correspondent == null ? null : new DocumentDetails.Label(d.Correspondent.Id, d.Correspondent.Name),
                d.Type == null ? null : new DocumentDetails.Label(d.Type.Id, d.Type.Name),
                d.Tags.OrderBy(t => t.Name).ThenBy(t => t.Id)
                    .Select(t => new DocumentDetails.Label(t.Id, t.Name)).ToList(),
                d.Fields.OrderBy(f => f.Field.Name).ThenBy(f => f.FieldId)
                    .Select(f => new DocumentDetails.Field(f.FieldId, f.Field.Name, f.Kind, f.Text, f.Date,
                        f.WholeNumber, f.Number, f.Boolean, f.Currency)).ToList(),
                d.Pages.OrderBy(p => p.Number)
                    .Select(p => new DocumentDetails.Page(p.Id, p.Number, p.SourceNumber, p.Texts.OrderBy(t => t.Engine)
                        .Select(t => new DocumentDetails.PageText(t.Engine, t.Text)).ToList())).ToList(),
                d.Assets.OrderBy(a => a.Kind).ThenBy(a => a.Id)
                    .Select(a => new DocumentDetails.Asset(a.Id, a.Kind, a.Sha256, a.MediaType, a.Pages.OrderBy(p => p.Number)
                        .Select(p => new DocumentDetails.AssetPage(p.PageId, p.Number)).ToList())).ToList(),
                d.Jobs.OrderBy(j => j.JobId).Select(j => j.JobId).ToList(),
                d.ReviewEvidence.OrderBy(e => e.Id).Select(e => new DocumentDetails.Evidence(
                    e.Target, e.TargetName, e.Value, e.Quote, e.EvidenceGrade, e.Grade, e.Reason)).ToList(),
                d.Revision,
                Array.Empty<DocumentDetails.Correction>()))
            .SingleOrDefaultAsync(cancellationToken);
        if (result is not null)
        {
            if (result.Source.Namespace.StartsWith("paperless:", StringComparison.Ordinal))
            {
                var json = await db.Documents.AsNoTracking().Where(d => d.Id == id)
                    .Select(d => d.SourceMetadataJson).SingleAsync(cancellationToken);
                if (json is not null)
                {
                    var source = JsonSerializer.Deserialize<PaperlessDocument>(json)
                        ?? throw new InvalidDataException("Invalid imported source metadata.");
                    result = result with
                    {
                        ImportedContent = new(source.Content
                            ?? throw new InvalidDataException("Imported source text is missing."), source.Notes),
                    };
                }
            }
            var corrections = await db.Set<DocumentCorrection>().AsNoTracking().Where(c => c.DocumentId == id)
                .OrderByDescending(c => c.Revision).Select(c => new
                {
                    c.Id,
                    c.Revision,
                    c.ReviewedBy,
                    c.ReviewedAt,
                    c.BeforeJson,
                    c.AfterJson,
                }).ToListAsync(cancellationToken);
            result = result with
            {
                Corrections = corrections.Select(c => new DocumentDetails.Correction(c.Id, c.Revision, c.ReviewedBy,
                    c.ReviewedAt, DocumentMetadataSnapshot.FromJson(c.BeforeJson),
                    DocumentMetadataSnapshot.FromJson(c.AfterJson))).ToArray(),
            };
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static IQueryable<Document> VisibleTo(KennyDb db, SignedInUser caller) =>
        db.Documents.Where(d => (d.OwnerId == caller.Id || d.HouseholdVisible)
            && d.TrashedAt == null
            && db.Accounts.Any(a => a.Id == caller.Id && !a.Disabled && a.SecurityStamp == caller.SecurityStamp));

    internal static IQueryable<Document> OwnedTrash(KennyDb db, SignedInUser caller) =>
        db.Documents.Where(d => d.OwnerId == caller.Id && d.TrashedAt != null
            && db.Accounts.Any(a => a.Id == caller.Id && !a.Disabled && a.SecurityStamp == caller.SecurityStamp));
}
