namespace Kenny.Core.Tags;

/// <summary>What importing the archive context's rules did: the tags added, and the rules left out because their tag exists.</summary>
public sealed record TagImportResult(int Added, int Existing);
