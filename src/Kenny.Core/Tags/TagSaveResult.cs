namespace Kenny.Core.Tags;

/// <summary>The outcome of saving or removing a tag: its ID, or the problem that left everything unchanged.</summary>
public sealed record TagSaveResult(TagProblem? Problem, int? Id = null)
{
    public bool Saved => Problem is null;
}
