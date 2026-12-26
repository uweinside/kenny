namespace Kenny.Core.Documents;

/// <summary>An accessible archive document together with the vocabulary needed by the correction form.</summary>
public sealed record DocumentEditorSnapshot(
    DocumentDetails Document,
    IReadOnlyList<DocumentDetails.Label> Correspondents,
    IReadOnlyList<DocumentDetails.Label> Types,
    IReadOnlyList<DocumentDetails.Label> Tags,
    IReadOnlyList<DocumentEditorSnapshot.Field> Fields)
{
    /// <summary>An available custom field definition, including definitions with no current value.</summary>
    public sealed record Field(int Id, string Name, DocumentFieldKind Kind);
}
