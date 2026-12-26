namespace Kenny.Core.Tags;

/// <summary>Tags seen on the bounded set of similar, visible accepted documents.</summary>
public sealed record TagPrecedentResult(IReadOnlyCollection<string> Tags)
{
    public static readonly TagPrecedentResult Empty = new(Array.Empty<string>());
}
