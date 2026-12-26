namespace Kenny.Core.Documents;

/// <summary>An archive record whose identity does not depend on a job, file or metadata value.</summary>
public sealed class Document
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required int OwnerId { get; init; }
    public int Revision { get; set; } = 1;
    public bool HouseholdVisible { get; set; }
    public required string Source { get; init; }
    public required string SourceItemId { get; init; }
    public int SourcePart { get; init; } = 1;
    public DateTimeOffset? FiledAt { get; init; }
    public string? ReviewedBy { get; init; }
    public DateTimeOffset? ReviewedAt { get; init; }
    public DateTimeOffset? TrashedAt { get; set; }
    public required string Title { get; set; }
    public string Summary { get; set; } = "";
    /// <summary>Unmapped source metadata retained without inventing page provenance.</summary>
    public string? SourceMetadataJson { get; init; }
    public DateOnly? DocumentDate { get; set; }
    public int? CorrespondentId { get; set; }
    public Correspondent? Correspondent { get; set; }
    public int? TypeId { get; set; }
    public DocumentType? Type { get; set; }
    public IList<DocumentTag> Tags { get; } = new List<DocumentTag>();
    public IList<DocumentFieldValue> Fields { get; } = new List<DocumentFieldValue>();
    public IList<DocumentPage> Pages { get; } = new List<DocumentPage>();
    public IList<DocumentAsset> Assets { get; } = new List<DocumentAsset>();
    public IList<DocumentJob> Jobs { get; } = new List<DocumentJob>();
    public IList<DocumentReviewEvidence> ReviewEvidence { get; } = new List<DocumentReviewEvidence>();
    public IList<DocumentCorrection> Corrections { get; } = new List<DocumentCorrection>();
    public IList<DocumentEmbedding> Embeddings { get; } = new List<DocumentEmbedding>();
}
