using Kenny.Core.Rules;

namespace Kenny.Core.Tags;

/// <summary>
/// Deterministic subject-term matches in OCR. A hit must start and end at a Unicode word boundary, so a customer
/// number never matches inside a longer identifier and a person name never matches inside a longer word.
/// </summary>
public static class TagTextMatcher
{
    public static IReadOnlyList<TagTextMatch> Match(TagCatalog catalog, string text)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(text);
        var normalized = Text.Norm(text);
        var matches = new List<TagTextMatch>();
        foreach (var definition in catalog.Definitions.Where(d => d.Subjects.Count > 0))
        {
            var terms = definition.Subjects.SelectMany(subject => subject.Terms.Prepend(subject.Name))
                .Where(term => term.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(term => Text.Length(term));
            foreach (var term in terms)
            {
                var value = Text.Norm(term);
                if (value.Length == 0)
                    continue;
                var match = Text.Match(normalized, @"(?<!\w)" + Text.Escape(value) + @"(?!\w)");
                if (!match.Success)
                    continue;
                matches.Add(new TagTextMatch(definition.Name, term, match.Value));
                break;
            }
        }
        return matches;
    }
}
