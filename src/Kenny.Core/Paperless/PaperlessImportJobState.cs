namespace Kenny.Core.Paperless;

/// <summary>Durable execution state of one Paperless import.</summary>
public enum PaperlessImportJobState
{
    Prepared,
    Running,
    Paused,
    Failed,
    Completed,
}
