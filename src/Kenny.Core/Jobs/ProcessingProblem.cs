namespace Kenny.Core.Jobs;

/// <summary>Why processing failed. The UI turns these into messages.</summary>
public enum ProcessingProblem
{
    /// <summary><c>ocrmypdf</c> is not installed.</summary>
    ToolMissing,

    /// <summary><c>ocrmypdf</c> failed or ran out of time.</summary>
    TesseractFailed,

    /// <summary>A page is not a JPEG or PNG (PDF-only scanners come later).</summary>
    UnsupportedPageFormat,

    /// <summary>An unexpected error in kenny; the log has the details.</summary>
    Error,

    /// <summary>The job was still being processed when its archive was exported; restoring does not continue it.</summary>
    Interrupted,
}
