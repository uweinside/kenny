using Kenny.Core.Rules;

namespace Kenny.Core.Documents;

/// <summary>The proposal evidence retained with one human acceptance.</summary>
public sealed class DocumentReviewEvidence
{
    public int Id { get; init; }
    public Guid DocumentId { get; init; }
    public required TargetKind Target { get; init; }
    public required string TargetName { get; init; }
    public required string Value { get; init; }
    public required string Quote { get; init; }
    public required EvidenceGrade EvidenceGrade { get; init; }
    public required ValueGrade Grade { get; init; }
    public ReviewReason? Reason { get; init; }
}
