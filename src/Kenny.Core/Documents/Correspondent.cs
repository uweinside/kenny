namespace Kenny.Core.Documents;

/// <summary>An archive correspondent shared by documents.</summary>
public sealed class Correspondent
{
    public int Id { get; init; }
    public required string Name { get; set; }
}
