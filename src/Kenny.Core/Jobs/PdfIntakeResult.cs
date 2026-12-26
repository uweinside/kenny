namespace Kenny.Core.Jobs;

/// <summary>The independent outcome of one file in a multi-PDF intake request.</summary>
public sealed record PdfIntakeResult(
    string FileName,
    string? JobId,
    bool ExactDuplicate,
    PdfIntakeProblem? Problem)
{
    public bool Succeeded => JobId is not null && Problem is null;
}
