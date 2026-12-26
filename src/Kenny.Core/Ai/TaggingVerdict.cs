namespace Kenny.Core.Ai;

/// <summary>One validated verdict from the separate tagging task.</summary>
public sealed record TaggingVerdict(
    string Candidate,
    string Tag,
    TaggingVerdictKind Kind,
    string Reason,
    string Quote);
