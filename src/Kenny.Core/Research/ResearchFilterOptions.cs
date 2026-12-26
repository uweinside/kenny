using Kenny.Core.Documents;

namespace Kenny.Core.Research;

/// <summary>Archive vocabulary available to the research filters.</summary>
public sealed record ResearchFilterOptions(
    IReadOnlyList<DocumentDetails.Label> Correspondents,
    IReadOnlyList<DocumentDetails.Label> Types,
    IReadOnlyList<DocumentDetails.Label> Tags);
