namespace Kenny.Core.Research;

/// <summary>One group of search results. Label and month are UI-ready grouping keys, not persisted metadata.</summary>
public sealed record ResearchGroup(string? Label, DateOnly? Month, IReadOnlyList<ResearchPreview> Previews);
