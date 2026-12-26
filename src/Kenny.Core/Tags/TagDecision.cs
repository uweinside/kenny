using Kenny.Core.Ai;
using Kenny.Core.Rules;

namespace Kenny.Core.Tags;

/// <summary>
/// One tag that at least one independent signal spoke for. The definition name remains available for a yearly tag;
/// <see cref="Name"/> is the concrete name shown in the review.
/// </summary>
public sealed record TagDecision(
    string Definition,
    string Name,
    EvidenceGrade Evidence,
    ValueGrade Grade,
    ReviewReason? Reason,
    string Quote,
    string Detail,
    IReadOnlyList<TagSignal> Signals,
    TaggingVerdictKind Verdict);
