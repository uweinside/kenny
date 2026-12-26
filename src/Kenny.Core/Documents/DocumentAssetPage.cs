namespace Kenny.Core.Documents;

/// <summary>Maps a stable document page to a 1-based page in an original or derivative.</summary>
public sealed class DocumentAssetPage
{
    public Guid DocumentId { get; init; }
    public Guid AssetId { get; init; }
    public Guid PageId { get; init; }
    public DocumentPage? Page { get; init; }
    public required int Number { get; init; }
}
