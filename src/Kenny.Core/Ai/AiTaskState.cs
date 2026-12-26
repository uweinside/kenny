namespace Kenny.Core.Ai;

/// <summary>The persisted lifecycle of a logical AI task.</summary>
public enum AiTaskState
{
    Running,
    Succeeded,
    Skipped,
    Failed,
    Cancelled,
}
