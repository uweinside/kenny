namespace Kenny.Core.Documents;

/// <summary>The durable filing state for one immutable source key.</summary>
public enum DocumentSourceState
{
    Missing,
    Filed,
    PermanentlyDeleted,
}

/// <summary>The filing state and existing document ID, when present.</summary>
public sealed record DocumentSourceLookup(DocumentSourceState State, Guid? DocumentId);
