namespace Kenny.Core.Research;

/// <summary>The bounded evidence found inside a visible scope.</summary>
public sealed record ResearchEvidenceSet(IReadOnlyList<ResearchEvidence> Pages, bool TooLarge = false);
