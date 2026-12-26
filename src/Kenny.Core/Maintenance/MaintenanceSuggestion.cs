namespace Kenny.Core.Maintenance;

/// <summary>A ranked, read-only archive correction proposal and the documents it affects.</summary>
public sealed record MaintenanceSuggestion(
    string Id,
    MaintenanceSuggestionKind Kind,
    MaintenanceImpact Impact,
    int ImpactScore,
    int AffectedDocumentCount,
    IReadOnlyList<Guid> DocumentIds,
    IReadOnlyList<MaintenanceEvidence> Evidence)
{
    /// <summary>The suggestion's 1-based position in the deterministic report.</summary>
    public int Rank { get; init; }
}
