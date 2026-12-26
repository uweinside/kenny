namespace Kenny.Core.Maintenance;

/// <summary>A durable, account-owned review of one ranked maintenance suggestion snapshot.</summary>
public sealed class MaintenanceSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required int OwnerId { get; init; }
    public int VisibleDocumentCount { get; init; }
    public MaintenanceSessionState State { get; set; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Updated { get; set; }
    public IList<MaintenanceSessionItem> Items { get; } = new List<MaintenanceSessionItem>();
}

/// <summary>One immutable suggestion scope and its one-time human decision.</summary>
public sealed class MaintenanceSessionItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SessionId { get; init; }
    public required string SuggestionId { get; init; }
    public required MaintenanceSuggestionKind Kind { get; init; }
    public required MaintenanceImpact Impact { get; init; }
    public int ImpactScore { get; init; }
    public int Rank { get; init; }
    public Guid[] DocumentIds { get; init; } = [];
    public required string EvidenceJson { get; init; }
    public MaintenanceSessionDecision? Decision { get; set; }
    public MaintenanceSessionItemState State { get; set; }
    public DateTimeOffset? Decided { get; set; }
    public bool StopAfter { get; set; }
    public string? Problem { get; set; }
    public IList<MaintenanceSessionChange> Changes { get; } = new List<MaintenanceSessionChange>();
}

/// <summary>A checkpoint for one document in a confirmed, scope-complete maintenance correction.</summary>
public sealed class MaintenanceSessionChange
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ItemId { get; init; }
    public Guid DocumentId { get; init; }
    public int Revision { get; init; }
    public required string DraftJson { get; init; }
    public MaintenanceSessionChangeState State { get; set; }
    public int? CorrectionRevision { get; set; }
    public DateTimeOffset? Completed { get; set; }
}
