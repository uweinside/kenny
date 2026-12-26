namespace Kenny.Core.Research;

/// <summary>One account's resumable research filters, grouping and selected archive document IDs.</summary>
public sealed class ResearchWorkspace
{
    public int AccountId { get; init; }
    public required string StateJson { get; set; }
    public DateTimeOffset Changed { get; set; }
}
