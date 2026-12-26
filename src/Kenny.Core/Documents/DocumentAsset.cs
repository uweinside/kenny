namespace Kenny.Core.Documents;

/// <summary>A reference to archive bytes by hash, not a local path or a job artifact.</summary>
public sealed class DocumentAsset
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DocumentId { get; init; }
    public required DocumentAssetKind Kind { get; init; }
    public required string Sha256 { get; init; }
    public required string MediaType { get; init; }
    public IList<DocumentAssetPage> Pages { get; } = new List<DocumentAssetPage>();
}
