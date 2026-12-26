namespace Kenny.Core.Tags;

/// <summary>A completed or partially completed trial. A problem is explicit; no archive data is changed.</summary>
public sealed record TagTrialResult(
    TagTrialProblem? Problem,
    IReadOnlyList<TagTrialResultItem> Items,
    decimal ActualCostUsd,
    int Requests);
