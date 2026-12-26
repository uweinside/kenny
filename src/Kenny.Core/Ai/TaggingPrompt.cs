using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core.Rules;
using Kenny.Core.Tags;

namespace Kenny.Core.Ai;

/// <summary>The separate tag-decision task: candidate definitions in the system message, OCR and metadata as user data.</summary>
public static class TaggingPrompt
{
    public const int Version = 1;
    public const int MaxOcrCharacters = MetadataPrompt.MaxOcrCharacters;

    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly string Head = Resource().TrimEnd('\n');

    /// <summary>Candidate definitions only; manual tags and plain vocabulary never reach the provider.</summary>
    public static IReadOnlyList<TagDefinition> Candidates(TagCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Definitions.Where(definition => definition.IsDefined && definition.Mode != TagMode.Manual).ToList();
    }

    public static string System(IReadOnlyList<TagDefinition> candidates, string? formatError = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var prompt = Head + CandidatesJson(candidates).ToJsonString(Json);
        if (!string.IsNullOrEmpty(formatError))
            prompt += "\nKorrigiere folgenden Formatfehler beim neuen Versuch: " + formatError + " . Halte das JSON-Schema exakt ein.";
        return prompt;
    }

    /// <summary>The complete OCR plus the checked metadata proposal, never a previous tag list.</summary>
    public static string User(ModelReply proposal, string ocrText)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(ocrText);
        var metadata = new JsonObject
        {
            ["titel"] = proposal.Title,
            ["datum"] = proposal.Date,
            ["korrespondent"] = proposal.Correspondent,
            ["typ"] = proposal.DocumentType,
            ["kurz"] = proposal.Summary,
        };
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["OCR"] = MetadataPrompt.Limit(ocrText),
            ["metadaten"] = metadata,
        }, Json);
    }

    internal static JsonArray CandidatesJson(IReadOnlyList<TagDefinition> candidates)
    {
        return new JsonArray([.. candidates.Select(candidate => (JsonNode)new JsonObject
        {
            ["name"] = candidate.Name,
            ["regel"] = candidate.Rule,
            ["nicht"] = candidate.Exclusion,
            ["betrifft"] = new JsonArray([.. candidate.Subjects.Select(subject =>
                (JsonNode)new JsonObject
                {
                    ["name"] = subject.Name,
                    ["begriffe"] = new JsonArray([.. subject.Terms.Select(term => (JsonNode)term)]),
                })]),
            ["reichweite"] = candidate.Reach == TagReach.Mentioned ? "erwähnt" : "direkt_betroffen",
        })]);
    }

    static string Resource()
    {
        using var stream = typeof(TaggingPrompt).Assembly.GetManifestResourceStream("Kenny.Core.Ai.Prompts.tagging.txt")
            ?? throw new InvalidOperationException("Prompt resource tagging.txt is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
