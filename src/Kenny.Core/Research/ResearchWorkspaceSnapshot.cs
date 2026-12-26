namespace Kenny.Core.Research;

/// <summary>The persisted workspace and one grouped, bounded page of current archive results.</summary>
public sealed record ResearchWorkspaceSnapshot(
    ResearchWorkspaceState State,
    ResearchFilterOptions Options,
    IReadOnlyList<ResearchGroup> Groups,
    int ResultCount,
    IReadOnlyList<ResearchSelectedDocument> SelectedDocuments);
