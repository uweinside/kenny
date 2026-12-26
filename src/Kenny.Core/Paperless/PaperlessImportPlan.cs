using Kenny.Core.Documents;

namespace Kenny.Core.Paperless;

/// <summary>An in-memory projection, not a filing request. Only <see cref="Report"/> is safe to share.</summary>
public sealed record PaperlessImportPlan(
    IReadOnlyList<PaperlessImportPlan.VocabularyEntry> Vocabulary,
    IReadOnlyList<PaperlessImportPlan.DocumentEntry> Documents,
    PaperlessImportReport Report)
{
    /// <summary>A proposed Kenny vocabulary entry, keyed by Paperless kind and ID within this export.</summary>
    public sealed record VocabularyEntry(PaperlessImportReport.SourceKind Kind, int Id, string Name,
        DocumentFieldKind? FieldKind = null);

    /// <summary>Metadata and an original digest keyed by the Kenny source identity, without any assigned Kenny IDs.</summary>
    public sealed record DocumentEntry(DocumentDetails.SourceLink Source, string Title, DateOnly? Date, string? OriginalSha256,
        int? Correspondent, int? DocumentType, IReadOnlyList<int> Tags, IReadOnlyList<DocumentDetails.Field> Fields,
        IReadOnlyList<int> DocumentLinks, PaperlessDocument SourceDocument);
}
