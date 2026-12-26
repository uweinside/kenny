namespace Kenny.Core.Documents;

/// <summary>A person, family, property or vehicle a tag covers, with the terms it appears under in documents.</summary>
public sealed class DocumentTagSubject
{
    public int Id { get; init; }
    public int TagId { get; init; }
    /// <summary>The place in the tag's list, from 0.</summary>
    public int Position { get; init; }
    public required string Name { get; init; }
    public string[] Terms { get; init; } = [];
}
