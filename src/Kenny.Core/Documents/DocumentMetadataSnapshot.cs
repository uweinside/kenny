using System.Text.Json;

namespace Kenny.Core.Documents;

/// <summary>The metadata values captured before or after a confirmed archive correction.</summary>
public sealed record DocumentMetadataSnapshot(
    string Title,
    string Summary,
    DateOnly? DocumentDate,
    string? Correspondent,
    string? Type,
    IReadOnlyList<string> Tags,
    IReadOnlyList<DocumentMetadataSnapshot.Field> Fields)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A custom-field value in its human-readable form, including a money currency.</summary>
    public sealed record Field(int Id, string Name, DocumentFieldKind Kind, string Value);

    internal string ToJson() => JsonSerializer.Serialize(this, Json);

    internal static DocumentMetadataSnapshot FromJson(string json) =>
        JsonSerializer.Deserialize<DocumentMetadataSnapshot>(json, Json)
        ?? throw new JsonException("Archive correction history is invalid.");
}
