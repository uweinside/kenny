using System.Text;

namespace Kenny.Core.Rules;

/// <summary>
/// Correspondent names (OmNom <c>company</c>, <c>name_in_text</c>, <c>match_partners</c>, <c>same_party</c>, <c>without_party</c>).
/// Names that differ only in legal form, case or punctuation are the same; different legal forms stay apart.
/// </summary>
public static class Partners
{
    static readonly HashSet<string> LegalForms = ["gmbh", "mbh", "ag", "kg", "kgaa", "co", "se", "ohg", "ug", "ev", "ek", "eg", "gbr"];
    static readonly HashSet<string> LegalFormsInText = ["gmbh", "mbh", "ag", "kg", "kgaa", "co", "se", "ohg", "ug", "ev"];
    static readonly HashSet<string> TitleStopWords = ["und", "der", "die", "das", "von", "für"];

    /// <summary>The name without legal form, and its legal forms, for comparing spellings.</summary>
    public static (string Core, IReadOnlyList<string> Forms) Company(string name)
    {
        var text = Text.Replace(Text.Norm(name).Normalize(NormalizationForm.FormKC), @"\be\.\s*([vkg])\b", "e$1");
        var words = Text.Words(text).Select(Text.Flat).Where(w => w.Length > 0 && w != "und").ToList();
        var core = string.Concat(words.Where(w => !LegalForms.Contains(w)));
        return core.Length > 0
            ? (core, words.Where(LegalForms.Contains).ToList())
            : (string.Concat(words), []);
    }

    /// <summary>True when the name, without its legal form, appears as consecutive whole words in the text.</summary>
    public static bool NameInText(string name, string text)
    {
        static List<string> Split(string s) => Text.Words(s.Normalize(NormalizationForm.FormKC)).Select(Text.Flat).ToList();
        var words = Split(name).Where(w => !LegalFormsInText.Contains(w)).ToList();
        return Text.Length(string.Concat(words)) >= 3
            && (" " + string.Join(' ', Split(text)) + " ").Contains(" " + string.Join(' ', words) + " ", StringComparison.Ordinal);
    }

    /// <summary>
    /// Maps each proposed spelling to the name to use: an existing correspondent, a new name
    /// (the most frequent spelling of its group) or unclear when several candidates fit.
    /// </summary>
    /// <param name="names">Proposed spellings with how often each was proposed.</param>
    /// <param name="existing">Names of the correspondents Paperless already has.</param>
    public static IReadOnlyDictionary<string, PartnerMatch> Match(IReadOnlyList<KeyValuePair<string, int>> names, IReadOnlyList<string> existing)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(existing);
        var counts = names.ToDictionary(n => n.Key, n => n.Value, StringComparer.Ordinal);
        var have = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var forms = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fresh = new List<(string Key, string Form, List<string> Names)>();
        var result = new Dictionary<string, PartnerMatch>(StringComparer.Ordinal);

        foreach (var x in existing)
            Get(have, Company(x).Core).Add(x);
        foreach (var x in names.Select(n => n.Key).Concat(existing))
        {
            var (key, form) = Company(x);
            if (form.Count > 0 && !Get(forms, key).Contains(FormKey(form)))
                Get(forms, key).Add(FormKey(form));
        }

        foreach (var n in names.Select(n => n.Key))
        {
            var (key, formList) = Company(n);
            var form = FormKey(formList);
            var known = Get(have, key);
            var keyForms = Get(forms, key);
            var same = known.Where(x => Text.Norm(x) == Text.Norm(n)).ToList();
            if (same.Count == 0)
                same = known.Where(x => FormKey(Company(x).Forms) == form).ToList();
            if (same.Count == 0 && keyForms.Count < 2)
                same = known;
            var bare = form.Length == 0 || known.Any(x => Company(x).Forms.Count == 0);

            if (same.Count == 1)
                result[n] = new PartnerMatch(same[0], PartnerMatchKind.Existing);
            else if (same.Count > 0 || (bare && keyForms.Count > 1))
                result[n] = new PartnerMatch("", PartnerMatchKind.Unclear);
            else
            {
                // Here a spelling without legal form has at most one form among its relatives.
                var groupForm = form.Length > 0 ? form : keyForms.FirstOrDefault() ?? "";
                var group = fresh.FindIndex(g => g.Key == key && g.Form == groupForm);
                if (group < 0)
                    fresh.Add((key, groupForm, [n]));
                else
                    fresh[group].Names.Add(n);
            }
        }

        foreach (var (_, _, group) in fresh)
        {
            var best = group.Aggregate((a, b) => Better(b, a, counts) ? b : a);
            foreach (var n in group)
                result[n] = new PartnerMatch(best, PartnerMatchKind.New);
        }
        return result;
    }

    /// <summary>True when a title part names one of the parties: all its words, legal forms aside, appear in the name.</summary>
    public static bool SameParty(string part, IEnumerable<string?> names)
    {
        static HashSet<string> WordsOf(string s) =>
            Text.Words(Text.Norm(s)).Where(w => !LegalForms.Contains(w) && !TitleStopWords.Contains(w)).ToHashSet(StringComparer.Ordinal);
        var a = WordsOf(part);
        return a.Count > 0 && names.Any(n => !string.IsNullOrEmpty(n) && a.IsSubsetOf(WordsOf(n)));
    }

    /// <summary>
    /// Drops the last part of a title such as <c>Stromvertrag – Bestätigung – Stadtwerke</c> when it names the
    /// correspondent, because Paperless shows the correspondent in front of the title.
    /// </summary>
    public static string WithoutParty(string title, IEnumerable<string?> names)
    {
        ArgumentNullException.ThrowIfNull(title);
        var parts = Text.Split(title, " [–-] ");
        return parts.Length > 1 && SameParty(parts[^1], names) ? string.Join(" – ", parts[..^1]) : title;
    }

    // Python max(group, key=(count, len, name)); the later of equal candidates loses.
    static bool Better(string candidate, string current, Dictionary<string, int> counts)
    {
        var c = counts[candidate].CompareTo(counts[current]);
        if (c != 0)
            return c > 0;
        c = Text.Length(candidate).CompareTo(Text.Length(current));
        return c != 0 ? c > 0 : string.CompareOrdinal(candidate, current) > 0;
    }

    static string FormKey(IReadOnlyList<string> forms) => string.Join('\u0001', forms);

    static List<string> Get(Dictionary<string, List<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        return list;
    }
}

public enum PartnerMatchKind
{
    /// <summary>An existing correspondent.</summary>
    Existing,

    /// <summary>A correspondent to create.</summary>
    New,

    /// <summary>Several candidates fit; a person chooses.</summary>
    Unclear,
}

/// <summary>The name to use for a proposed spelling; empty when unclear.</summary>
public sealed record PartnerMatch(string Name, PartnerMatchKind Kind);
