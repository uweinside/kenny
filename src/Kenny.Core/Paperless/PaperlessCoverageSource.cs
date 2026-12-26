namespace Kenny.Core.Paperless;

/// <summary>
/// The expected read projection from a complete, independent export of the same archive scope,
/// not from the REST account being checked.
/// </summary>
public sealed record PaperlessCoverageSource(
    IReadOnlyList<PaperlessCoverageDocument> Documents,
    IReadOnlyList<PaperlessLabel> Correspondents,
    IReadOnlyList<PaperlessLabel> DocumentTypes,
    IReadOnlyList<PaperlessLabel> Tags,
    IReadOnlyList<PaperlessLabel> StoragePaths,
    IReadOnlyList<PaperlessCustomField> CustomFields);
