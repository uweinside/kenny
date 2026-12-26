namespace Kenny.Core.Tags;

/// <summary>A bounded, visible sample and its provider estimate. Preparing it sends no paid request.</summary>
public sealed record TagTrialPlan(
    Guid Id,
    TagDefinition Definition,
    int WithTag,
    int WithoutTag,
    decimal EstimatedCostUsd)
{
    internal IReadOnlyList<TagTrialItem> Items { get; init; } = [];
    public int Count => Items.Count;
}
