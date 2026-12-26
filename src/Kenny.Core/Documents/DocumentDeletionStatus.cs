namespace Kenny.Core.Documents;

/// <summary>The all-or-nothing outcome of a move to trash or restore.</summary>
public enum DocumentDeletionStatus
{
    Succeeded,
    NotFound,
    SelectionChanged,
    NotOwned,
    NotTrashed,
}

/// <summary>The command outcome without a success-shaped fallback.</summary>
public sealed record DocumentDeletionResult(DocumentDeletionStatus Status, int Count = 0);
