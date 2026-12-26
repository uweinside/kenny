namespace Kenny.Core.Ai;

/// <summary>The tagging task's validated JSON, or why it has no reply, plus its own usage and cost.</summary>
public sealed record TagAnalysisResult(string? ReplyJson, AnalysisProblem? Problem, ChatUsage Usage, decimal CostUsd, int Requests);
