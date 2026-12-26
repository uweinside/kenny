namespace Kenny.Core.Settings;

/// <summary>An export failure with the path and a safe diagnostic category, never private JSON.</summary>
public sealed class ArchiveContextExportException(string path, ArchiveContextExportProblem problem, Exception inner)
    : Exception($"Archive context export to {path} failed.", inner)
{
    public string Path { get; } = path;
    public ArchiveContextExportProblem Problem { get; } = problem;
}
