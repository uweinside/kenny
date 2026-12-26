using Kenny.Core.Documents;

namespace Kenny.Core.Research;

/// <summary>The complete persisted research workspace; it contains no job or draft state.</summary>
public sealed record ResearchWorkspaceState
{
    public DocumentSearchRequest Filters { get; init; } = new();
    public IReadOnlyList<Guid> SelectedIds { get; init; } = [];
    public ResearchGroupBy GroupBy { get; init; } = ResearchGroupBy.None;
    public ResearchView View { get; init; } = ResearchView.Grid;
}
