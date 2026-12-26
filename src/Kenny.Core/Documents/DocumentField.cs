namespace Kenny.Core.Documents;

/// <summary>The name and declared type of an archive custom field.</summary>
public sealed class DocumentField
{
    public int Id { get; init; }
    public required string Name { get; set; }
    public required DocumentFieldKind Kind { get; set; }
}
