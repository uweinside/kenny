using Microsoft.Extensions.AI;

namespace Kenny.Core.Ai;

/// <summary>One provider response after the shared task budget reservation has been applied.</summary>
public sealed record AiChatReply(ChatResponse Response, ChatAnswer? ProviderAnswer, bool BudgetExceeded, decimal CostUsd);
