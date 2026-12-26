using Pgvector;

namespace Kenny.Core.Documents;

/// <summary>A model-specific vector for document metadata or one engine's page text.</summary>
public sealed class DocumentEmbedding
{
    public long Id { get; init; }
    public required Guid DocumentId { get; init; }
    public Guid? PageId { get; init; }
    public PageTextEngine? Engine { get; init; }
    public required string SourceId { get; init; }
    public required string Model { get; init; }
    public int DocumentRevision { get; init; }
    public required Vector Vector { get; init; }
    public DateTimeOffset IndexedAt { get; init; }
}
