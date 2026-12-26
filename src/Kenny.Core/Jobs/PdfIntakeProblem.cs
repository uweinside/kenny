namespace Kenny.Core.Jobs;

/// <summary>An expected result for one uploaded PDF.</summary>
public enum PdfIntakeProblem
{
    NoFile,
    NotPdf,
    TooLarge,
    TooManyFiles,
    TooManyPages,
    InvalidPdf,
    ToolMissing,
    Error,
}
