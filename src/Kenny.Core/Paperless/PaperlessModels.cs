using System.Text.Json.Nodes;

namespace Kenny.Core.Paperless;

/// <summary>The kinds of labels Kenny reads, with their API path.</summary>
public enum LabelKind
{
    Correspondent,
    DocumentType,
    Tag,
    StoragePath,
}

/// <summary>A correspondent, document type, tag or storage path. Only tags can have a parent.</summary>
public sealed record PaperlessLabel(int Id, string Name, int? Parent = null);

/// <summary>A custom field definition; <see cref="DataType"/> as Paperless names it (<c>monetary</c>, <c>date</c>, <c>string</c>, …).</summary>
public sealed record PaperlessCustomField(int Id, string Name, string DataType);

/// <summary>A custom field value of a document; the value as Paperless returns it.</summary>
public sealed record PaperlessFieldValue(int Field, JsonNode? Value);

/// <summary>A document's metadata as Paperless returns it. <see cref="Content"/> only when asked for.</summary>
public sealed record PaperlessDocument(
    int Id,
    string Title,
    string? Created,
    int? Correspondent,
    int? DocumentType,
    IReadOnlyList<int> Tags,
    int? Owner,
    IReadOnlyList<PaperlessFieldValue> CustomFields,
    IReadOnlyList<string> Notes,
    string? Content,
    int? StoragePath = null);
