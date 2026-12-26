namespace Kenny.Core.Documents;

/// <summary>An archive classification shared by documents.</summary>
public sealed class DocumentType
{
    public int Id { get; init; }
    public required string Name { get; set; }
}
