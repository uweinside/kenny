namespace Kenny.Core.Documents;

public enum DocumentCorrectionProblem
{
    TitleMissing,
    TitleTooLong,
    DateInvalid,
    LabelTooLong,
    FieldInvalid,
}

/// <summary>A field-level reason a confirmed archive correction cannot be stored.</summary>
public sealed record DocumentEditProblem(
    DocumentCorrectionProblem Problem,
    string Field,
    string? Detail = null);
