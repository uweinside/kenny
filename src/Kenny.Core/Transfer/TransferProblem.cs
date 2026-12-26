namespace Kenny.Core.Transfer;

/// <summary>Why an export, a check or a restore stopped. The UI turns these into messages.</summary>
public enum TransferProblem
{
    /// <summary>The transfer or archive folder has too little free space.</summary>
    NotEnoughSpace,

    /// <summary>A stored file of a document or job is missing or damaged; the detail names it by ID.</summary>
    SourceFileDamaged,

    /// <summary>Open jobs kept changing while their files were being copied.</summary>
    JobsKeepChanging,

    /// <summary>The file is not a Kenny export.</summary>
    NotAnArchive,

    /// <summary>The archive is cut off, or a part of it does not match its checksum.</summary>
    Damaged,

    /// <summary>A required part of the archive is missing.</summary>
    Incomplete,

    /// <summary>The archive contains links, unsafe or repeated names, or other entries Kenny never writes.</summary>
    Unsafe,

    /// <summary>The archive exceeds the configured limits.</summary>
    TooLarge,

    /// <summary>The archive's format version is newer than this Kenny understands.</summary>
    NewerVersion,

    /// <summary>The archive needs a feature this Kenny does not have.</summary>
    UnknownCapability,

    /// <summary>A record has a value Kenny cannot store.</summary>
    InvalidRecord,

    /// <summary>A record refers to something the archive does not contain.</summary>
    BrokenReference,

    /// <summary>This Kenny already contains data.</summary>
    NotEmpty,

    /// <summary>Something was added to this Kenny while the archive was being restored.</summary>
    ChangedMeanwhile,

    /// <summary>The archive is no longer the one that was checked.</summary>
    ArchiveChanged,

    /// <summary>Other work kept Kenny from finishing.</summary>
    Busy,

    /// <summary>A folder could not be read or written.</summary>
    StorageFailed,

    /// <summary>The database refused or lost the operation.</summary>
    DatabaseFailed,

    /// <summary>Kenny stopped while the operation was running.</summary>
    Interrupted,

    /// <summary>An unexpected error; the log has its type.</summary>
    Error,
}
