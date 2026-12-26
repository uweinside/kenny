namespace Kenny.Core.Ai;

/// <summary>Identifies the job, document or external source an AI task belongs to without carrying content.</summary>
public sealed record AiTaskSource(
    string? JobId = null,
    Guid? DocumentId = null,
    string? Source = null,
    string? SourceItemId = null,
    int? SourcePart = null)
{
    public static AiTaskSource ForJob(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        return new AiTaskSource(JobId: jobId);
    }

    public static AiTaskSource ForDocument(Guid documentId) =>
        documentId == Guid.Empty ? throw new ArgumentException("The document ID is empty.", nameof(documentId)) : new AiTaskSource(DocumentId: documentId);

    /// <summary>Identifies one item and part in an external source archive.</summary>
    public static AiTaskSource ForSource(string source, string itemId, int part)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        return new(Source: source, SourceItemId: itemId, SourcePart: part);
    }
}
