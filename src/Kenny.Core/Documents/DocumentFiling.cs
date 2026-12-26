using Kenny.Core.Rules;

namespace Kenny.Core.Documents;

/// <summary>One source part to file, with vocabulary IDs already resolved by the caller.</summary>
public sealed record DocumentFiling(
    DocumentDetails.SourceLink Source,
    int OwnerId,
    string Title,
    IReadOnlyList<DocumentFiling.Page> Pages,
    IReadOnlyList<DocumentFiling.Asset> Assets)
{
    public bool HouseholdVisible { get; init; }
    public string Summary { get; init; } = "";
    /// <summary>Optional JSON source metadata to retain alongside the mapped document.</summary>
    public string? SourceMetadataJson { get; init; }
    public DateOnly? DocumentDate { get; init; }
    public int? CorrespondentId { get; init; }
    public int? TypeId { get; init; }
    public IReadOnlyList<int> TagIds { get; init; } = [];
    public IReadOnlyList<Field> Fields { get; init; } = [];
    public IReadOnlyList<string> JobIds { get; init; } = [];
    public string? ReviewedBy { get; init; }
    public DateTimeOffset? ReviewedAt { get; init; }
    public IReadOnlyList<Evidence> ReviewChecks { get; init; } = [];

    /// <summary>A page in document order with its 1-based source number and available text.</summary>
    public sealed record Page(int Number, int SourceNumber, IReadOnlyList<DocumentDetails.PageText> Texts);

    /// <summary>Bytes from the stream's current position. The caller retains ownership of the stream.</summary>
    public sealed record Asset(DocumentAssetKind Kind, string MediaType, Stream Content, IReadOnlyList<AssetPage> Pages);

    /// <summary>Maps a 1-based asset position to a 1-based document page number.</summary>
    public sealed record AssetPage(int Number, int DocumentPageNumber);

    /// <summary>A custom field value in the shape required by its existing definition.</summary>
    public sealed record Field(int FieldId, string? Text = null, DateOnly? Date = null, long? WholeNumber = null,
        decimal? Number = null, bool? Boolean = null, string? Currency = null);

    /// <summary>A retained proposal check for a value that the person reviewed.</summary>
    public sealed record Evidence(TargetKind Target, string TargetName, string Value, string Quote,
        EvidenceGrade EvidenceGrade, ValueGrade Grade, ReviewReason? Reason);
}
