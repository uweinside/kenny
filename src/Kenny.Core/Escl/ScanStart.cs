namespace Kenny.Core.Escl;

public enum ScanStartProblem
{
    /// <summary>503: the scanner is busy.</summary>
    Busy,
    /// <summary>409: the scanner refused the job, for example because the feeder is empty.</summary>
    Conflict,
    /// <summary>201 without a usable job address.</summary>
    NoJobAddress,
    /// <summary>Any other HTTP status.</summary>
    Refused,
}

/// <summary>The job address, or why the scanner did not start a job.</summary>
public sealed record ScanStart(Uri? Job, ScanStartProblem? Problem, int StatusCode);
