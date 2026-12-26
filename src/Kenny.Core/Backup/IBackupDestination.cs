namespace Kenny.Core.Backup;

/// <summary>Writes one private backup package to a storage destination.</summary>
public interface IBackupDestination
{
    /// <summary>Opens private staging for a named backup package.</summary>
    Task<IBackupWrite> OpenAsync(string name, CancellationToken cancellationToken);
}
