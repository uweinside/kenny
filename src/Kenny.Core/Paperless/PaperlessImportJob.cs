namespace Kenny.Core.Paperless;

/// <summary>A durable one-time Paperless import, with only counts, IDs and diagnostic codes.</summary>
public sealed class PaperlessImportJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required int OwnerId { get; init; }
    public required string SourceNamespace { get; init; }
    public required string PlanSha256 { get; init; }
    public PaperlessImportMode Mode { get; init; }
    public PaperlessImportJobState State { get; set; }
    public int ExpectedSourceRows { get; set; }
    public int ExpectedDocuments { get; set; }
    public int ExpectedOriginalReferences { get; set; }
    public int ExpectedDistinctOriginals { get; set; }
    public int ExpectedTagAssignments { get; set; }
    public int ExpectedFieldValues { get; set; }
    public int ExpectedRelationshipReferences { get; set; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Updated { get; set; }
    public IList<PaperlessImportCheckpoint> Checkpoints { get; } = new List<PaperlessImportCheckpoint>();
    public IList<PaperlessImportIssueRow> Issues { get; } = new List<PaperlessImportIssueRow>();
}

/// <summary>The checkpoint for one D3 source key.</summary>
public sealed class PaperlessImportCheckpoint
{
    public Guid JobId { get; init; }
    public required string SourceItemId { get; init; }
    public int SourcePart { get; init; } = 1;
    public required string ExpectedSha256 { get; init; }
    public PaperlessImportCheckpointState State { get; set; }
    public int Attempts { get; set; }
    public Guid? DocumentId { get; set; }
    public string? Problem { get; set; }
    public DateTimeOffset? Completed { get; set; }
}

/// <summary>A non-sensitive issue captured from mapping or import execution.</summary>
public sealed class PaperlessImportIssueRow
{
    public long Id { get; init; }
    public Guid JobId { get; init; }
    public PaperlessImportIssueOrigin Origin { get; init; }
    public required PaperlessImportReport.IssueKind Kind { get; init; }
    public required PaperlessImportReport.SourceKind Source { get; init; }
    public int SourceId { get; init; }
    public required string Field { get; init; }
    public required string Reason { get; init; }
    public int? RelatedId { get; init; }
    public int? FieldId { get; init; }
}
