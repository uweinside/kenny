using System.Text.Json.Nodes;
using Kenny.Core.Rules;

namespace Kenny.Core.Tags;

/// <summary>
/// The tags for the people, households, communities, properties and vehicles of the archive context (docs/design.md,
/// "Tags"): each with the words it appears under in documents, and the context's own rule for its kind. The added German
/// sentences match the language of those rules.
/// </summary>
public static class ContextTags
{
    public static IReadOnlyList<TagDefinition> For(ArchiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var personRule = Rule(context, "personenregel");
        var fullNames = context.Raw["personen"] as JsonObject ?? [];
        TagSubject Person(string name) => new(name, [fullNames[name]?.ToString() ?? ""]);

        return
        [
            .. context.Persons.Select(name => Definition(name, personRule, [Person(name)])),
            .. context.Households.Select(household => Definition(
                household.Name,
                personRule + " Der Haushalt passt, wenn eine zugehörige Person direkt betroffen ist.",
                household.Members.Count > 0
                    ? household.Members.Select(Person)
                    : [new(household.Name, [])])),
            .. context.Communities.Select(name => Definition(
                name, "Nur taggen, wenn diese Gemeinschaft ausdrücklich beteiligt ist.", [new(name, [])])),
            .. context.Properties.Select(property => Definition(
                property.Name,
                Rule(context, "immobilienregel"),
                // The street alone, not the town: every letter to someone there names the town.
                [new(property.Name, [property.Address.Split(", ")[0], .. property.Tenants, .. property.FormerTenants])])),
            .. context.Vehicles.Select(vehicle => Definition(
                vehicle.Name,
                Rule(context, "fahrzeugregel"),
                [new(vehicle.Name, [vehicle.Plate ?? "", vehicle.Model, .. vehicle.Keywords])])),
        ];
    }

    static string Rule(ArchiveContext context, string key) => context.Raw[key]?.ToString() ?? "";

    // What the context holds beyond a tag's limits is left out, so that one long entry does not lose the tag.
    static TagDefinition Definition(string name, string rule, IEnumerable<TagSubject> subjects)
    {
        var definition = TagStore.Normalize(new TagDefinition(name) { Rule = rule, Subjects = [.. subjects] });
        return definition with
        {
            Rule = definition.Rule.Length > TagStore.MaxRuleLength ? definition.Rule[..TagStore.MaxRuleLength] : definition.Rule,
            Subjects = [.. definition.Subjects
                .Where(subject => subject.Name.Length is > 0 and <= TagStore.MaxNameLength)
                .DistinctBy(subject => subject.Name, StringComparer.Ordinal)
                .Take(TagStore.MaxSubjects)
                .Select(subject => new TagSubject(subject.Name, [.. subject.Terms
                    .Where(term => term.Length <= TagStore.MaxNameLength && term != subject.Name)
                    .Take(TagStore.MaxTerms)]))],
        };
    }
}
