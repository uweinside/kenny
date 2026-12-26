namespace Kenny.Core.Documents;

/// <summary>A related job, independent of the document's durable source key.</summary>
public sealed class DocumentJob
{
    public Guid DocumentId { get; init; }
    public required string JobId { get; init; }
}
