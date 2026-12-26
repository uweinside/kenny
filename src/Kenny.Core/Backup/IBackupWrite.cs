namespace Kenny.Core.Backup;

/// <summary>Writes and atomically publishes one backup package.</summary>
public interface IBackupWrite : IAsyncDisposable
{
    /// <summary>The timestamped package name.</summary>
    string Name { get; }

    /// <summary>Writes a regular file below the private package root.</summary>
    Task WriteFileAsync(string relativePath, Stream content, CancellationToken cancellationToken);

    /// <summary>Publishes the staged package as complete.</summary>
    Task CompleteAsync(CancellationToken cancellationToken);

    /// <summary>Discards private staging without publishing a package.</summary>
    Task AbortAsync(CancellationToken cancellationToken);
}
