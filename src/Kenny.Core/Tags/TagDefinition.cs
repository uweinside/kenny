using Kenny.Core.Rules;

namespace Kenny.Core.Tags;

/// <summary>
/// What the user tells Kenny about a tag (docs/design.md, "Tags"): when it applies, when it does not, whom it covers,
/// how closely a document must concern them, and whether Kenny fills it in, suggests it or leaves it to a person.
/// </summary>
public sealed record TagDefinition(string Name)
{
    /// <summary>The placeholder in the name of a yearly tag, as in OmNom's <c>Steuer JJJJ</c>.</summary>
    public const string YearPlaceholder = "JJJJ";

    /// <summary>
    /// Tags that record what the owner has done with a document. No text shows that, so they are always manual
    /// (decision 28).
    /// </summary>
    public static readonly IReadOnlyList<string> StatusTags = ["Bezahlt", "ToDo", "Paid", "To do"];

    // An import is cautious with the tax tags OmNom never proposed: they start as suggestions.
    static readonly string[] ImportedAsSuggestion = ["Steuerrelevant", "Steuer " + YearPlaceholder];

    /// <summary>When the tag applies, in the user's words.</summary>
    public string Rule { get; init; } = "";

    /// <summary>When the tag does not apply although the rule seems to fit.</summary>
    public string Exclusion { get; init; } = "";

    public TagReach Reach { get; init; }

    public TagMode Mode { get; init; }

    public IReadOnlyList<TagSubject> Subjects { get; init; } = [];

    /// <summary>True when Kenny has something to decide the tag by. Other tags are vocabulary for people only.</summary>
    public bool IsDefined => Rule.Length > 0 || Subjects.Count > 0;

    /// <summary>True for a definition that stands for one tag per year.</summary>
    public bool IsYearly => Name.Contains(YearPlaceholder, StringComparison.Ordinal);

    /// <summary>True when <paramref name="tag"/> is this yearly definition with a year from 1900 to 2099.</summary>
    public bool MatchesYear(string tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return IsYearly
            && Text.FullMatch(tag, string.Join(@"(?:19|20)\d\d", Name.Split(YearPlaceholder).Select(Text.Escape))).Success;
    }

    /// <summary>The definition a rule from OmNom's <c>tagregeln</c> becomes when the user imports it.</summary>
    public static TagDefinition Imported(string name, string rule)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new TagDefinition(name) { Rule = Text.Clean(rule), Mode = ImportedMode(name) };
    }

    /// <summary>The mode an imported tag starts with; the migration that copied the stored rules uses the same names.</summary>
    public static TagMode ImportedMode(string name) =>
        StatusTags.Contains(name) ? TagMode.Manual
        : ImportedAsSuggestion.Contains(name) ? TagMode.Suggest
        : TagMode.Prefill;
}
