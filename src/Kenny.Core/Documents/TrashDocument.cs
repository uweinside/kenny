namespace Kenny.Core.Documents;

/// <summary>A recoverably deleted document in the owner's trash.</summary>
public sealed record TrashDocument(
    Guid Id,
    string Title,
    DateTimeOffset TrashedAt,
    int Revision,
    DateOnly? DocumentDate,
    string? Correspondent);
