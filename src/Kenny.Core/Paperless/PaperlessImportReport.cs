namespace Kenny.Core.Paperless;

/// <summary>The deterministic, value-free result of comparing an export with Kenny's import projection.</summary>
public sealed record PaperlessImportReport(
    IReadOnlyList<PaperlessImportReport.InventoryCount> Inventory,
    int ExpectedOriginalReferences,
    int ExpectedDistinctOriginals,
    int ExpectedTagAssignments,
    int ExpectedFieldValues,
    IReadOnlyList<int[]> ExactDuplicates,
    IReadOnlyList<PaperlessImportReport.Issue> Issues)
{
    /// <summary>Number of source relationships checked against the complete inventory.</summary>
    public int ExpectedRelationshipReferences { get; init; }

    /// <summary>Paperless IDs are scoped to their source kind.</summary>
    public enum SourceKind { Document, Correspondent, DocumentType, Tag, StoragePath, CustomField }

    /// <summary>Distinguishes projection gaps, missing or ambiguous relationships, and inconsistent source data.</summary>
    public enum IssueKind { Unsupported, UnresolvedLink, Discrepancy }

    /// <summary>Source rows (including invalid and duplicate rows) and projected entries for a kind.</summary>
    public sealed record InventoryCount(SourceKind Kind, int SourceRows, int Expected);

    /// <summary>A diagnostic containing only source identifiers and a fixed field and reason code.</summary>
    public sealed record Issue(IssueKind Kind, SourceKind Source, int Id, string Field, string Reason,
        int? RelatedId = null, int? FieldId = null);
}
