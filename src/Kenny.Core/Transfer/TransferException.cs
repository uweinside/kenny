namespace Kenny.Core.Transfer;

/// <summary>Stops an export, check or restore for a reason the person can be told.</summary>
internal sealed class TransferException(TransferProblem problem, string? detail = null, Exception? innerException = null)
    : Exception($"{problem}: {detail}", innerException)
{
    public TransferFailure Failure { get; } = new(problem, detail);
}
