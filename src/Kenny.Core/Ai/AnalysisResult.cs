namespace Kenny.Core.Ai;

/// <summary>The outcome of the metadata analysis: the validated reply as JSON, or why there is none, plus tokens and cost.</summary>
public sealed record AnalysisResult(string? ReplyJson, AnalysisProblem? Problem, ChatUsage Usage, decimal CostUsd, int Requests);
