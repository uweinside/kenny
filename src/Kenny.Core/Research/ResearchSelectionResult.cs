namespace Kenny.Core.Research;

/// <summary>The result of exporting or downloading the currently persisted selection.</summary>
public sealed record ResearchSelectionResult(ResearchSelectionStatus Status, byte[] Content);
