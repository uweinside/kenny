namespace Kenny.Core.Paperless;

/// <summary>Safe-to-display progress for the development import.</summary>
public sealed record DevPaperlessImportStatus(
    DevPaperlessImportState State, PaperlessProblem? CoverageProblem = null, PaperlessImportResult? Result = null)
{
    public DevPaperlessImportFailure? Failure { get; init; }
    public IReadOnlyList<PaperlessImportReport.Issue> Issues { get; init; } = [];
}

public enum DevPaperlessImportFailure
{
    InvalidExport,
    ExportUnavailable,
    ImportFailed,
    Interrupted,
}

public enum DevPaperlessImportState
{
    Idle,
    Running,
    Paused,
    Completed,
    Failed,
    Unauthorized,
    InvalidTarget,
}
