namespace Kenny.Core.Paperless;

/// <summary>
/// A detached import progress and reconciliation snapshot. <see cref="PermanentlyDeletedDocuments"/> counts source keys
/// whose documents the garbage collection removed; they are never refiled, so such an import no longer reconciles.
/// </summary>
public sealed record PaperlessImportResult(
    Guid JobId,
    PaperlessImportMode Mode,
    PaperlessImportJobState State,
    int ExpectedSourceRows,
    int ExpectedDocuments,
    int FiledDocuments,
    int FailedDocuments,
    int PendingDocuments,
    int PermanentlyDeletedDocuments,
    int ExpectedOriginalReferences,
    int VerifiedOriginalReferences,
    int ExpectedDistinctOriginals,
    int VerifiedDistinctOriginals,
    int ExpectedTagAssignments,
    int FiledTagAssignments,
    int ExpectedFieldValues,
    int FiledFieldValues,
    int ExpectedRelationshipReferences,
    int VerifiedRelationshipReferences,
    int DryRunDiscrepancies,
    int ExecutionIssues,
    IReadOnlyList<PaperlessImportCheckpointResult> Checkpoints)
{
    public bool IsReconciled =>
        PendingDocuments == 0 && FailedDocuments == 0 && FiledDocuments == ExpectedDocuments
        && VerifiedOriginalReferences == ExpectedOriginalReferences
        && VerifiedDistinctOriginals == ExpectedDistinctOriginals
        && FiledTagAssignments == ExpectedTagAssignments
        && FiledFieldValues == ExpectedFieldValues
        && VerifiedRelationshipReferences == ExpectedRelationshipReferences;
}

/// <summary>Progress for one source key, without source metadata.</summary>
public sealed record PaperlessImportCheckpointResult(
    string SourceItemId,
    int SourcePart,
    PaperlessImportCheckpointState State,
    int Attempts,
    Guid? DocumentId,
    string? Problem);
