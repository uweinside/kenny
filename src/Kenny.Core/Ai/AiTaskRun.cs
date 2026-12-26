namespace Kenny.Core.Ai;

/// <summary>Provenance for one logical AI task. Prompts, replies and document content are deliberately absent.</summary>
public sealed class AiTaskRun
{
    public long Id { get; init; }
    public required string Name { get; init; }
    public string? JobId { get; init; }
    public Guid? DocumentId { get; init; }
    public string? Source { get; init; }
    public string? SourceItemId { get; init; }
    public int? SourcePart { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public int PromptVersion { get; init; }
    public required string CheckVersion { get; init; }
    public AiTaskState State { get; set; }
    public string? Outcome { get; set; }
    public int Requests { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public long MicroUsd { get; set; }
    public DateTimeOffset Started { get; init; }
    public DateTimeOffset? Completed { get; set; }
    public IList<AiTaskCheck> Checks { get; } = new List<AiTaskCheck>();
}
