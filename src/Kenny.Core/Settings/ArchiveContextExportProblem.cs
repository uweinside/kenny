namespace Kenny.Core.Settings;

/// <summary>Why <c>context.json</c> could not be replaced atomically.</summary>
public enum ArchiveContextExportProblem
{
    NotWritable,
    Io,
}
