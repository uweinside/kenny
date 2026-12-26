namespace Kenny.Core.Documents;

/// <summary>Archive search criteria. All supplied filters must match; date bounds are inclusive.</summary>
public sealed record DocumentSearchRequest
{
    public string? Text { get; init; }
    public int? CorrespondentId { get; init; }
    public int? TypeId { get; init; }
    public IReadOnlyList<int> TagIds { get; init; } = [];
    public DateOnly? FromDate { get; init; }
    public DateOnly? ThroughDate { get; init; }
    public IReadOnlyList<DocumentNumericRange> NumericRanges { get; init; } = [];
    public IReadOnlyList<Guid> DocumentIds { get; init; } = [];
    public DocumentSearchSort Sort { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 25;
}
