namespace Kenny.Core.Maintenance;

/// <summary>Outcome of an administrator's garbage collection.</summary>
public enum TrashCollectionStatus
{
    /// <summary>The trash is empty and every recorded file is gone.</summary>
    Completed,

    /// <summary>Other work or another Kenny process is active; nothing changed.</summary>
    Busy,

    /// <summary>Wrong confirmation, or the caller is not a current administrator; nothing changed.</summary>
    Refused,

    /// <summary>The trash changed since the administrator looked at it; nothing changed.</summary>
    Changed,

    /// <summary>The run stopped with an error; committed removals stay recorded for the next run.</summary>
    Failed,

    /// <summary>The documents are gone, but some recorded files could not be deleted yet.</summary>
    CompletedWithLeftovers,
}
