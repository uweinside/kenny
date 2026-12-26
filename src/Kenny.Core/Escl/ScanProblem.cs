namespace Kenny.Core.Escl;

/// <summary>Why a scan ended without all its pages. The UI turns these into messages (docs/design.md, "Error cases").</summary>
public enum ScanProblem
{
    /// <summary>No connection, or the scanner did not answer.</summary>
    Unreachable,

    /// <summary>Still processing another job after the busy wait.</summary>
    Busy,

    /// <summary>Stopped, down or in an unknown state after the busy wait.</summary>
    NotReady,

    FeederEmpty,
    PaperJam,
    DoorOpen,

    /// <summary>The device ended the job (<c>410 Gone</c>) without reporting a jam.</summary>
    Aborted,

    /// <summary>No page arrived within the stall timeout; the eSCL job was cancelled.</summary>
    PageTimeout,

    /// <summary>The glass delivered no page.</summary>
    NoPage,

    /// <summary>The scanner refused the job settings.</summary>
    Refused,

    /// <summary>The scanner answered with something kenny cannot read.</summary>
    InvalidResponse,

    Cancelled,

    /// <summary>kenny restarted while the scan was running.</summary>
    Interrupted,

    /// <summary>An unexpected error in kenny; the log has the details.</summary>
    Error,
}
