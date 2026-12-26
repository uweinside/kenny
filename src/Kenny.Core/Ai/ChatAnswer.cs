namespace Kenny.Core.Ai;

/// <summary>
/// One chat answer: the reply text without reasoning, the tokens and the finish reason, or the failure.
/// Reasoning is dropped here and never stored or logged.
/// </summary>
public sealed record ChatAnswer(string? Content, ChatUsage Usage, string? FinishReason, ChatFailure? Failure, int StatusCode);
