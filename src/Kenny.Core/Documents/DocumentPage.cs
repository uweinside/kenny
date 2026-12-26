namespace Kenny.Core.Documents;

/// <summary>A stable page with separate 1-based archive order and source-page numbering.</summary>
public sealed class DocumentPage
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DocumentId { get; init; }
    public required int Number { get; set; }
    public required int SourceNumber { get; init; }
    public IList<DocumentPageText> Texts { get; } = new List<DocumentPageText>();
}
