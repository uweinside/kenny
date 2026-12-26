namespace Kenny.Core.Ai;

/// <summary>Tokens of one chat request. Reasoning tokens are part of the completion tokens.</summary>
public sealed record ChatUsage(int PromptTokens, int CompletionTokens, int ReasoningTokens)
{
    public static readonly ChatUsage None = new(0, 0, 0);

    public ChatUsage Add(ChatUsage other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(PromptTokens + other.PromptTokens, CompletionTokens + other.CompletionTokens, ReasoningTokens + other.ReasoningTokens);
    }
}
