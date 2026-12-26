namespace Kenny.Core.Research;

/// <summary>One factual statement backed only by verified citations.</summary>
public sealed record ResearchClaim(string Text, IReadOnlyList<ResearchCitation> Citations);
