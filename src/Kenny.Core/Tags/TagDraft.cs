namespace Kenny.Core.Tags;

/// <summary>A new tag (<see cref="Id"/> null) or an edit of the tag that was loaded with <see cref="Snapshot"/>.</summary>
public sealed record TagDraft(int? Id, string? Snapshot, TagDefinition Definition);
