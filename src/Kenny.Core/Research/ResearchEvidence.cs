namespace Kenny.Core.Research;

/// <summary>One visible page made available to the answer provider as evidence.</summary>
public sealed record ResearchEvidence(
    Guid DocumentId,
    Guid PageId,
    int PageNumber,
    string DocumentTitle,
    DateOnly? DocumentDate,
    string Text);
