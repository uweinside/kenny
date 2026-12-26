using System.Text.Json;
using Kenny.Core.Rules;
using Kenny.Core.Tags;

namespace Kenny.Core.Ai;

/// <summary>The complete, validated reply of the separate tagging task. It contains private model content and stays in the job folder.</summary>
public sealed record TaggingReply(IReadOnlyList<TaggingVerdict> Verdicts)
{
    /// <summary>
    /// Reads an already validated job file. Definitions may have changed since the task ran, so candidate existence and
    /// completeness are checked again by <see cref="TagProposalService"/> instead of being required here.
    /// </summary>
    public static TaggingReply Read(string content)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tags", out var tags)
            || tags.ValueKind != JsonValueKind.Array)
            throw new JsonException("The stored tag reply is invalid.");
        var verdicts = new List<TaggingVerdict>();
        foreach (var item in tags.EnumerateArray())
        {
            if (!String(item, "name", out var name) || !String(item, "tag", out var tag)
                || !String(item, "urteil", out var verdict) || !String(item, "grund", out var reason)
                || !String(item, "beleg", out var quote))
                throw new JsonException("The stored tag reply is invalid.");
            var kind = verdict.Trim().ToLowerInvariant() switch
            {
                "ja" => TaggingVerdictKind.Yes,
                "nein" => TaggingVerdictKind.No,
                "unsicher" => TaggingVerdictKind.Unsure,
                _ => throw new JsonException("The stored tag reply has an invalid verdict."),
            };
            verdicts.Add(new(name, tag, kind, reason, quote));
        }
        return new(verdicts);
    }

    /// <summary>Parses the reply and validates that every candidate has exactly one verdict.</summary>
    public static (TaggingReply? Reply, string? Error) Parse(
        string content,
        IReadOnlyList<TagDefinition> candidates,
        string ocrText)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            return (null, "JSON ungültig bei Zeichen " + (ex.BytePositionInLine ?? 0));
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "JSON-Objekt erwartet");
            if (!root.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
                return (null, "tags fehlt oder ist kein Array");
            var byName = candidates.ToDictionary(candidate => candidate.Name, StringComparer.Ordinal);
            var verdicts = new List<TaggingVerdict>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in tags.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return (null, "tags enthält Nicht-Objekt");
                if (!String(item, "name", out var name) || !String(item, "tag", out var tag)
                    || !String(item, "urteil", out var verdict) || !String(item, "grund", out var reason)
                    || !String(item, "beleg", out var quote))
                    return (null, "ein Tag-Eintrag enthält einen fehlenden oder nicht-textlichen Schlüssel");
                if (!byName.TryGetValue(name, out var definition))
                    return (null, "unbekannter Tag-Kandidat: " + name);
                if (!seen.Add(name))
                    return (null, "doppelter Tag-Kandidat: " + name);
                if (reason.Trim().Length == 0 || reason.Length > 500)
                    return (null, "grund muss zwischen 1 und 500 Zeichen lang sein");
                if (quote.Length > 500)
                    return (null, "beleg ist länger als 500 Zeichen");
                TaggingVerdictKind kind;
                switch (verdict.Trim().ToLowerInvariant())
                {
                    case "ja":
                        kind = TaggingVerdictKind.Yes;
                        break;
                    case "nein":
                        kind = TaggingVerdictKind.No;
                        break;
                    case "unsicher":
                        kind = TaggingVerdictKind.Unsure;
                        break;
                    default:
                        return (null, "urteil ist nicht ja, nein oder unsicher");
                }
                if (kind == TaggingVerdictKind.Yes)
                {
                    if (definition.IsYearly ? !definition.MatchesYear(tag) : tag != definition.Name)
                        return (null, "tag ist kein konkreter Name des Kandidaten " + name);
                    if (quote.Trim().Length == 0 || Evidence.Grade(quote, ocrText) != EvidenceGrade.Verbatim)
                        return (null, "beleg eines Ja-Urteils steht nicht wörtlich im OCR");
                }
                else if (quote.Length > 0 && Evidence.Grade(quote, ocrText) != EvidenceGrade.Verbatim)
                {
                    return (null, "beleg steht nicht wörtlich im OCR");
                }
                verdicts.Add(new(name, tag, kind, Text.Clean(reason), Text.Clean(quote)));
            }
            var missing = byName.Keys.Where(name => !seen.Contains(name)).ToList();
            if (missing.Count > 0)
                return (null, "fehlende Tag-Urteile: " + string.Join(", ", missing));
            return (new(verdicts), null);
        }
    }

    static bool String(JsonElement element, string key, out string value)
    {
        if (element.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String)
        {
            value = node.GetString() ?? "";
            return true;
        }
        value = "";
        return false;
    }
}
