namespace Kenny.Core.Documents;

/// <summary>An immutable confirmation of one metadata correction.</summary>
public sealed class DocumentCorrection
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DocumentId { get; init; }
    public int Revision { get; init; }
    public int ReviewedById { get; init; }
    public required string ReviewedBy { get; init; }
    public DateTimeOffset ReviewedAt { get; init; }
    public required string BeforeJson { get; init; }
    public required string AfterJson { get; init; }
}
