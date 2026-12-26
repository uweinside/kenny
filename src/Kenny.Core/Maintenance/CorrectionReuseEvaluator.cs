using System.Globalization;
using Kenny.Core.Documents;

namespace Kenny.Core.Maintenance;

/// <summary>Compares deterministic held-out metadata proposals; it never sends or saves document content.</summary>
public static class CorrectionReuseEvaluator
{
    /// <summary>
    /// Counts corrected and newly introduced value mistakes and groups identical mistakes that remain repeated
    /// after support. Repetition requires at least two held-out cases.
    /// </summary>
    public static CorrectionEvaluationReport Evaluate(IEnumerable<CorrectionEvaluationCase> cases)
    {
        ArgumentNullException.ThrowIfNull(cases);
        var inputs = cases.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        if (inputs.Count == 0)
            return new CorrectionEvaluationReport(0, 0, 0, 0, 0, []);
        if (inputs.Any(c => string.IsNullOrWhiteSpace(c.Id)) ||
            inputs.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != inputs.Count)
            throw new ArgumentException("Held-out cases need unique, non-empty IDs.", nameof(cases));

        var before = inputs.SelectMany(c => Mistakes(c.Id, c.Expected, c.WithoutSupport)).ToList();
        var after = inputs.SelectMany(c => Mistakes(c.Id, c.Expected, c.WithSupport)).ToList();
        var fixedCount = before.Count(mistake =>
            after.All(current => current.CaseId != mistake.CaseId || current.Target != mistake.Target));
        var newCount = after.Count(mistake =>
            before.All(current => current.CaseId != mistake.CaseId || current.Target != mistake.Target));
        var repeated = after
            .GroupBy(m => new { m.Target, m.Expected, m.Actual })
            .Where(group => group.Select(m => m.CaseId).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(group => new CorrectionEvaluationRepeatedMistake(
                group.Key.Target,
                group.Key.Expected,
                group.Key.Actual,
                group.Select(m => m.CaseId).Distinct(StringComparer.Ordinal).Count(),
                before.Count(m => m.Target == group.Key.Target && m.Expected == group.Key.Expected && m.Actual == group.Key.Actual),
                group.Select(m => m.CaseId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()))
            .OrderByDescending(m => m.Occurrences)
            .ThenBy(m => m.Target, StringComparer.Ordinal)
            .ThenBy(m => m.Actual, StringComparer.Ordinal)
            .ToList();
        return new CorrectionEvaluationReport(inputs.Count, before.Count, after.Count, fixedCount, newCount, repeated);
    }

    static IEnumerable<Mistake> Mistakes(string caseId, DocumentMetadataSnapshot expected, DocumentMetadataSnapshot actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        var expectedValues = Values(expected);
        var actualValues = Values(actual);
        foreach (var pair in expectedValues)
        {
            var actualValue = actualValues.GetValueOrDefault(pair.Key, "");
            if (!string.Equals(pair.Value, actualValue, StringComparison.Ordinal))
                yield return new Mistake(caseId, pair.Key, pair.Value, actualValue);
        }
        foreach (var pair in actualValues.Where(pair => !expectedValues.ContainsKey(pair.Key)))
            yield return new Mistake(caseId, pair.Key, "", pair.Value);
    }

    static SortedDictionary<string, string> Values(DocumentMetadataSnapshot snapshot) =>
        AddFields(new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["correspondent"] = snapshot.Correspondent ?? "",
            ["date"] = snapshot.DocumentDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
            ["summary"] = snapshot.Summary,
            ["tags"] = string.Join('\n', snapshot.Tags.Order(StringComparer.Ordinal)),
            ["title"] = snapshot.Title,
            ["type"] = snapshot.Type ?? "",
        }, snapshot.Fields);

    static SortedDictionary<string, string> AddFields(
        this SortedDictionary<string, string> values,
        IReadOnlyList<DocumentMetadataSnapshot.Field> fields)
    {
        foreach (var field in fields.OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.Id))
            values["field:" + field.Name] = field.Value;
        return values;
    }

    sealed record Mistake(string CaseId, string Target, string Expected, string Actual);
}
