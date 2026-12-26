namespace Kenny.Core.Maintenance;

/// <summary>One wrong value that remains repeated in the held-out supported proposals.</summary>
public sealed record CorrectionEvaluationRepeatedMistake(
    string Target,
    string Expected,
    string Actual,
    int Occurrences,
    int WithoutSupportOccurrences,
    IReadOnlyList<string> CaseIds);
