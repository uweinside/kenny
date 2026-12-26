namespace Kenny.Core.Transfer;

/// <summary>Everything the page shows; the same for every administrator, whoever started the work.</summary>
public sealed record TransferStatus
{
    public TransferActivity Activity { get; init; }
    public TransferProgress? Progress { get; init; }

    /// <summary>The last finished export.</summary>
    public ExportInfo? Export { get; init; }

    /// <summary>Why the last export stopped.</summary>
    public TransferFailure? ExportFailure { get; init; }
    public UploadInfo? Upload { get; init; }

    /// <summary>What the check found in the uploaded archive.</summary>
    public ArchiveSummary? Summary { get; init; }

    /// <summary>Why the last check or restore stopped.</summary>
    public TransferFailure? ImportFailure { get; init; }

    /// <summary>The last completed restore.</summary>
    public RestoreResult? Restored { get; init; }
}

public enum TransferActivity
{
    None,
    Exporting,
    Checking,
    Restoring,

    /// <summary>Removing the files of a restore that did not complete.</summary>
    CleaningUp,
}

/// <summary>Whether a command was accepted. The work itself continues in the background.</summary>
public enum TransferCommandResult
{
    Accepted,

    /// <summary>Something else is running.</summary>
    Busy,

    /// <summary>The caller is not a current administrator, or there is nothing to do this with.</summary>
    Refused,
}
