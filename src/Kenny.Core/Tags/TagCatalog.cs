using System.Text.Json.Nodes;
using Kenny.Core.Rules;

namespace Kenny.Core.Tags;

/// <summary>
/// The tag definitions the metadata request and the review checks work with. Tags without a definition are not part of
/// it: Kenny has nothing to decide them by, so they are never proposed.
/// </summary>
public sealed class TagCatalog
{
    const string DirectReach = "Nur taggen, wenn eine unter betrifft genannte Person oder Sache direkt betroffen ist, "
        + "etwa als Empfänger, Versicherte oder Vertragspartner.";
    const string MentionedReach = "Taggen, sobald eine unter betrifft genannte Person oder Sache im Dokument vorkommt.";

    public static readonly TagCatalog Empty = new([]);

    readonly Dictionary<string, TagDefinition> _byName = new(StringComparer.Ordinal);

    /// <summary>
    /// Keeps the definitions that have a rule or subjects, or are manual, in the given order. Of two with one name the
    /// first counts.
    /// </summary>
    public TagCatalog(IEnumerable<TagDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        Definitions = definitions.Where(d => (d.IsDefined || d.Mode == TagMode.Manual) && _byName.TryAdd(d.Name, d)).ToList();
    }

    public IReadOnlyList<TagDefinition> Definitions { get; }

    /// <summary>The definition that governs a tag: its own, or the yearly definition its name is a year of.</summary>
    public TagDefinition? Find(string tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return _byName.GetValueOrDefault(tag) ?? Definitions.FirstOrDefault(d => d.MatchesYear(tag));
    }

    /// <summary>
    /// The <c>tags</c> part of the metadata request. A definition with only a rule is the rule text, exactly as OmNom
    /// sends <c>tagregeln</c>; anything more becomes an object with German keys, like the rest of the Mistral contract.
    /// </summary>
    public JsonObject PromptJson()
    {
        var tags = new JsonObject();
        foreach (var definition in Definitions.Where(d => d.IsDefined))
        {
            if (definition.Exclusion.Length == 0 && definition.Subjects.Count == 0)
            {
                tags[definition.Name] = definition.Rule;
                continue;
            }
            var entry = new JsonObject();
            if (definition.Rule.Length > 0)
                entry["regel"] = definition.Rule;
            if (definition.Exclusion.Length > 0)
                entry["nicht"] = definition.Exclusion;
            if (definition.Subjects.Count > 0)
            {
                var subjects = new JsonObject();
                foreach (var subject in definition.Subjects)
                    subjects[subject.Name] = new JsonArray([.. subject.Terms.Select(term => (JsonNode)term)]);
                entry["betrifft"] = subjects;
                entry["reichweite"] = definition.Reach == TagReach.Mentioned ? MentionedReach : DirectReach;
            }
            tags[definition.Name] = entry;
        }
        return tags;
    }

    /// <summary>What an import makes of the <c>tagregeln</c> of an OmNom context, in the order of the file.</summary>
    public static TagCatalog FromContext(ArchiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new TagCatalog(context.TagRules.Select(rule => TagDefinition.Imported(rule.Key, rule.Value?.ToString() ?? "")));
    }
}
