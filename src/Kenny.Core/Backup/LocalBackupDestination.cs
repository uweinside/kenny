namespace Kenny.Core.Backup;

/// <summary>Publishes private timestamped backup folders on a local or bind-mounted NAS filesystem.</summary>
public sealed class LocalBackupDestination(string root) : IBackupDestination
{
    readonly string _root = RequireRoot(root);

    /// <summary>Opens a private staging directory below the destination root.</summary>
    public Task<IBackupWrite> OpenAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name is "." or "..")
            throw new ArgumentException("The backup name is not a safe folder name.", nameof(name));

        var staging = Path.Combine(_root, $".{name}.partial");
        Directory.CreateDirectory(staging);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var destination = Path.Combine(_root, name);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new BackupVerificationException($"Backup package already exists: {name}.");
        return Task.FromResult<IBackupWrite>(new LocalBackupWrite(name, staging, destination));
    }

    static string RequireRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var full = Path.GetFullPath(root);
        Directory.CreateDirectory(full);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return full;
    }

    sealed class LocalBackupWrite(string name, string staging, string destination) : IBackupWrite
    {
        bool _disposed;
        bool _completed;

        public string Name { get; } = name;

        public async Task WriteFileAsync(string relativePath, Stream content,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
            ArgumentNullException.ThrowIfNull(content);
            var normalized = relativePath.Replace('\\', '/');
            if (normalized.StartsWith('/')
                || normalized.Split('/').Any(part => part is "." or ".." or ""))
                throw new ArgumentException("The backup path is not relative and safe.", nameof(relativePath));

            var path = Path.Combine(staging, normalized.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous);
            await content.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(Path.Combine(staging, BackupManifestJson.FileName)))
                throw new BackupVerificationException("The staged backup has no manifest.");
            await BackupManifestJson.VerifyAsync(staging, cancellationToken).ConfigureAwait(false);
            Directory.Move(staging, destination);
            _completed = true;
        }

        public Task AbortAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_completed && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            _disposed = true;
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_disposed && !_completed)
                await AbortAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
