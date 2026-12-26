namespace Kenny.Core.Research;

/// <summary>A verified answer. Unknown or unvalidated model output never reaches this shape.</summary>
public sealed record ResearchAnswer(
    ResearchAnswerStatus Status,
    IReadOnlyList<ResearchClaim> Claims,
    ResearchArithmeticResult? Arithmetic,
    string? Explanation);
