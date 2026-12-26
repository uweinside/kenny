namespace Kenny.Core.Documents;

/// <summary>The document ID and revision a caller expects a mutation to change.</summary>
public sealed record DocumentMutationSelection(Guid DocumentId, int Revision);
