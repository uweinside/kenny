using Kenny.Core.Documents;

namespace Kenny.Core.Research;

/// <summary>A visible archive hit with the metadata needed for a grouped preview.</summary>
public sealed record ResearchPreview(
    Guid DocumentId,
    string Title,
    string Summary,
    DateOnly? DocumentDate,
    string? Correspondent,
    string? Type,
    Guid? PreviewAssetId,
    DocumentSearchHit.Passage? Match,
    IReadOnlyList<string> Tags);
