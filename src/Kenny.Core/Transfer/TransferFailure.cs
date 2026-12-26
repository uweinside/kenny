namespace Kenny.Core.Transfer;

/// <summary>A problem and where it is: an ID, a path inside the archive or a version, never document content.</summary>
public sealed record TransferFailure(TransferProblem Problem, string? Detail = null);
