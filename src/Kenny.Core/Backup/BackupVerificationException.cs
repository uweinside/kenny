namespace Kenny.Core.Backup;

/// <summary>A backup package or restore target failed explicit verification.</summary>
public sealed class BackupVerificationException : Exception
{
    public BackupVerificationException(string message)
        : base(message)
    {
    }

    public BackupVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
