namespace Kenny.Core.Documents;

/// <summary>A tombstone: the garbage collection removed this source's document, so it is never filed again.</summary>
public sealed class DeletedDocumentSource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Source { get; init; }
    public required string SourceItemId { get; init; }
    public int SourcePart { get; init; }
    public DateTimeOffset DeletedAt { get; init; }
}
