using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Tags;

/// <summary>
/// The general household tags a new or wiped archive starts with (docs/design.md, "Tags"). Both languages come from one
/// file, so they always describe the same set.
/// </summary>
public static class DefaultTags
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly Lazy<IReadOnlyList<Entry>> Entries = new(Load);

    /// <summary>The definitions in <paramref name="language"/>, or in English when Kenny does not support it.</summary>
    public static IReadOnlyList<TagDefinition> For(string? language) =>
        [.. Entries.Value.Select(entry =>
        {
            var text = language == UiLanguage.German ? entry.De : entry.En;
            return new TagDefinition(text.Name)
            {
                Rule = text.Rule,
                Exclusion = text.Exclusion,
                Mode = Enum.Parse<TagMode>(entry.Mode),
            };
        })];

    /// <summary>Adds the default tags to an archive that has none; the caller saves.</summary>
    internal static async Task SeedAsync(KennyDb db, string? language, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await db.Set<DocumentTag>().AnyAsync(cancellationToken).ConfigureAwait(false))
            return;
        db.Set<DocumentTag>().AddRange(For(language).Select(definition => Row(definition, now)));
    }

    /// <summary>A new tag row for a definition without subjects.</summary>
    internal static DocumentTag Row(TagDefinition definition, DateTimeOffset now) => new()
    {
        Name = definition.Name,
        Rule = definition.Rule,
        Exclusion = definition.Exclusion,
        Mode = definition.Mode,
        DefinitionChanged = now,
    };

    static List<Entry> Load()
    {
        using var stream = typeof(DefaultTags).Assembly.GetManifestResourceStream("Kenny.Core.Tags.Defaults.household-tags.json")
            ?? throw new InvalidOperationException("Resource household-tags.json is missing.");
        return JsonSerializer.Deserialize<List<Entry>>(stream, Json)
            ?? throw new InvalidOperationException("Resource household-tags.json is empty.");
    }

    sealed record Entry(Wording En, Wording De, string Mode = nameof(TagMode.Prefill));

    sealed record Wording(string Name, string Rule, string Exclusion);
}
