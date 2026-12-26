namespace Kenny.Core.Maintenance;

/// <summary>A snapshot of ranked suggestions from the documents visible to one caller.</summary>
public sealed record MaintenanceSuggestionReport(
    int VisibleDocumentCount,
    IReadOnlyList<MaintenanceSuggestion> Suggestions);
