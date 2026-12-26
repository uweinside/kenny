using System.Text.Json;

namespace Kenny.Core.Ai;

/// <summary>
/// The model's metadata proposal. The JSON keys are German, as in OmNom's prompt and schema:
/// <c>titel</c>, <c>datum</c>, <c>datumsbeleg</c>, <c>korrespondent</c>, <c>partnerbeleg</c>, <c>typ</c>, <c>typbeleg</c>,
/// <c>tags</c>, <c>felder</c>, <c>kurz</c>, <c>unsicher</c>, <c>entscheidung</c>, <c>nicht_vorhanden</c>.
/// </summary>
public sealed record ModelReply(
    string Title,
    string? Date,
    string DateQuote,
    string? Correspondent,
    string CorrespondentQuote,
    string? DocumentType,
    string TypeQuote,
    IReadOnlyList<TagProposal> Tags,
    IReadOnlyList<FieldProposal> Fields,
    string Summary,
    string Uncertain,
    string Decision,
    IReadOnlyList<string> NotPresent)
{
    /// <summary>
    /// Reads a reply leniently, as OmNom's checks do: values that are not strings count as missing,
    /// list entries that are not objects are skipped. Schema validation is a separate step.
    /// </summary>
    public static ModelReply FromJson(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object)
            throw new FormatException("The reply must be a JSON object.");
        return new ModelReply(
            Title: StringOrNull(reply, "titel") ?? "",
            Date: StringOrNull(reply, "datum"),
            DateQuote: ScalarText(reply, "datumsbeleg"),
            Correspondent: StringOrNull(reply, "korrespondent"),
            CorrespondentQuote: ScalarText(reply, "partnerbeleg"),
            DocumentType: StringOrNull(reply, "typ"),
            TypeQuote: ScalarText(reply, "typbeleg"),
            Tags: Objects(reply, "tags").Select(t => new TagProposal(ScalarText(t, "name"), ScalarText(t, "beleg"))).ToList(),
            Fields: Objects(reply, "felder").Select(f => new FieldProposal(
                ScalarText(f, "name"), StringOrNull(f, "wert"), TruthyText(f, "wert"), ScalarText(f, "beleg"))).ToList(),
            Summary: StringOrNull(reply, "kurz") ?? "",
            Uncertain: ScalarText(reply, "unsicher"),
            Decision: ScalarText(reply, "entscheidung"),
            NotPresent: reply.TryGetProperty("nicht_vorhanden", out var absent) && absent.ValueKind == JsonValueKind.Array
                ? absent.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : []);
    }

    public static ModelReply Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return FromJson(doc.RootElement);
    }

    static string? StringOrNull(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Python: str(value or ''), for quotations and remarks.
    static string ScalarText(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "True",
            _ => "",
        } : "";

    // A value that Python counts as true, as text; used to detect several values for one field.
    static string? TruthyText(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() is { Length: > 0 } s ? s : null,
            JsonValueKind.Number => v.TryGetDouble(out var d) && d != 0 ? v.GetRawText() : null,
            JsonValueKind.True => "True",
            _ => null,
        } : null;

    static IEnumerable<JsonElement> Objects(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];
}

/// <summary>A proposed tag with its quotation.</summary>
public sealed record TagProposal(string Name, string Quote);

/// <summary>A proposed custom field value. <c>Value</c> is null when the model did not give a string.</summary>
public sealed record FieldProposal(string Name, string? Value, string? ValueForComparison, string Quote);
