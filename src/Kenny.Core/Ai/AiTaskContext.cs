namespace Kenny.Core.Ai;

/// <summary>A started AI task. Calls made with it share one provenance and cost record.</summary>
public sealed class AiTaskContext(long runId, AiTaskDefinition definition)
{
    public long RunId { get; } = runId;
    public AiTaskDefinition Definition { get; } = definition;
    public int Requests { get; internal set; }
    public int PromptTokens { get; internal set; }
    public int CompletionTokens { get; internal set; }
    public long MicroUsd { get; internal set; }
}
