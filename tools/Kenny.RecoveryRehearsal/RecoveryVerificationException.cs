namespace Kenny.RecoveryRehearsal;

/// <summary>A restored recovery set is missing or does not match its database-backed manifest.</summary>
public sealed class RecoveryVerificationException : Exception
{
    public RecoveryVerificationException(string message)
        : base(message)
    {
    }

    public RecoveryVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
