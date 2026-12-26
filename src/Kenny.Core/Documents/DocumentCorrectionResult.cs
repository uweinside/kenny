namespace Kenny.Core.Documents;

public enum DocumentCorrectionStatus
{
    Saved,
    Unchanged,
    NotFound,
    Conflict,
    Invalid,
}

/// <summary>The outcome of a confirmed archive metadata correction.</summary>
public sealed record DocumentCorrectionResult(
    DocumentCorrectionStatus Status,
    IReadOnlyList<DocumentEditProblem> Problems)
{
    public static DocumentCorrectionResult Problem(DocumentCorrectionStatus status) => new(status, []);
}
