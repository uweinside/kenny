namespace Kenny.Core.Documents;

/// <summary>A detached archive read; byte references are not paths and do not grant access to files.</summary>
public sealed record DocumentDetails(
    Guid Id,
    int OwnerId,
    bool HouseholdVisible,
    DocumentDetails.SourceLink Source,
    DateTimeOffset? FiledAt,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt,
    string Title,
    string Summary,
    DateOnly? DocumentDate,
    DocumentDetails.Label? Correspondent,
    DocumentDetails.Label? Type,
    IReadOnlyList<DocumentDetails.Label> Tags,
    IReadOnlyList<DocumentDetails.Field> Fields,
    IReadOnlyList<DocumentDetails.Page> Pages,
    IReadOnlyList<DocumentDetails.Asset> Assets,
    IReadOnlyList<string> JobIds,
    IReadOnlyList<DocumentDetails.Evidence> ReviewChecks,
    int Revision,
    IReadOnlyList<DocumentDetails.Correction> Corrections)
{
    /// <summary>Document-wide source text and notes without fabricated page references.</summary>
    public SourceContent? ImportedContent { get; init; }

    public sealed record SourceContent(string Text, IReadOnlyList<string> Notes);

    /// <summary>A source namespace, its item identifier and the 1-based part taken from the item.</summary>
    public sealed record SourceLink(string Namespace, string ItemId, int Part);

    /// <summary>The person and time that accepted the values filed with the document.</summary>
    public sealed record ReviewInfo(string By, DateTimeOffset At);

    /// <summary>A shared archive vocabulary entry.</summary>
    public sealed record Label(int Id, string Name);

    /// <summary>A custom field with its declared type and matching native value.</summary>
    public sealed record Field(int Id, string Name, DocumentFieldKind Kind, string? Text, DateOnly? Date,
        long? WholeNumber, decimal? Number, bool? Boolean, string? Currency);

    /// <summary>A page in archive order, with its source number and available text.</summary>
    public sealed record Page(Guid Id, int Number, int SourceNumber, IReadOnlyList<PageText> Texts);

    /// <summary>Text produced by one engine for the containing page.</summary>
    public sealed record PageText(PageTextEngine Engine, string Text);

    /// <summary>One archived file and the pages it contains, ordered by position in the file.</summary>
    public sealed record Asset(Guid Id, DocumentAssetKind Kind, string Sha256, string MediaType,
        IReadOnlyList<AssetPage> Pages);

    /// <summary>A stable page reference and its position in the file.</summary>
    public sealed record AssetPage(Guid PageId, int Number);

    /// <summary>A proposal check retained for the human acceptance.</summary>
    public sealed record Evidence(Rules.TargetKind Target, string TargetName, string Value, string Quote,
        Rules.EvidenceGrade EvidenceGrade, Rules.ValueGrade Grade, Rules.ReviewReason? Reason);

    /// <summary>One confirmed metadata correction and the values before and after it.</summary>
    public sealed record Correction(Guid Id, int Revision, string ReviewedBy, DateTimeOffset ReviewedAt,
        DocumentMetadataSnapshot Before, DocumentMetadataSnapshot After);
}
