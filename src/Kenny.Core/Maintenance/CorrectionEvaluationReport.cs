namespace Kenny.Core.Maintenance;

/// <summary>The aggregate comparison of held-out proposals with and without correction support.</summary>
public sealed record CorrectionEvaluationReport(
    int CaseCount,
    int WithoutSupportMistakeCount,
    int WithSupportMistakeCount,
    int FixedMistakeCount,
    int NewMistakeCount,
    IReadOnlyList<CorrectionEvaluationRepeatedMistake> RepeatedMistakes);
