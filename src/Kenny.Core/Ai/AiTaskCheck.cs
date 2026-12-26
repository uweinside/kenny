namespace Kenny.Core.Ai;

/// <summary>A per-value check decision. It stores target names and outcomes, never values, quotations or reasoning.</summary>
public sealed class AiTaskCheck
{
    public long Id { get; init; }
    public long TaskRunId { get; init; }
    public required string Check { get; init; }
    public required string Target { get; init; }
    public required string Decision { get; init; }
    public string? Reason { get; init; }
}
