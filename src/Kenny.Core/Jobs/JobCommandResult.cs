namespace Kenny.Core.Jobs;

/// <summary>The answer to a command on a job. The UI turns these into messages.</summary>
public enum JobCommandResult
{
    Accepted,
    NotFound,
    UnknownScanner,
    UnknownPreset,

    /// <summary>A scan of this job is already running.</summary>
    ScanRunning,

    /// <summary>The job is not in a state that allows this command.</summary>
    WrongState,

    NoPages,

    /// <summary>Rescan needs a page to replace and the page-by-page mode.</summary>
    NothingToRescan,

    /// <summary>The job has no review draft or its saved draft does not pass validation.</summary>
    InvalidDraft,

    /// <summary>The browser is trying to save or accept a draft revision superseded by another browser.</summary>
    StaleDraft,

    /// <summary>The archive write failed; the review and its draft remain available for retry.</summary>
    FilingFailed,
}
