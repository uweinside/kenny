namespace Kenny.Core.Paperless;

/// <summary>Outcome of one source item's latest execution attempt.</summary>
public enum PaperlessImportCheckpointState
{
    Pending,
    Filed,
    Failed,
    PermanentlyDeleted,
}
