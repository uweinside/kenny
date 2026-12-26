namespace Kenny.Core.Tags;

/// <summary>
/// A tag as the settings page lists it. <see cref="Snapshot"/> identifies the stored state, so a save can tell that
/// somebody else changed the tag in the meantime.
/// </summary>
public sealed record TagRecord(int Id, TagDefinition Definition, DateTimeOffset DefinitionChanged, string Snapshot);
