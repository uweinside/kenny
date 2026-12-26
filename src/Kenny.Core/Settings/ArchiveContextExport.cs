namespace Kenny.Core.Settings;

/// <summary>A completed atomic export that can still restore the previous private file if the database commit fails.</summary>
public sealed class ArchiveContextExport : IDisposable
{
    string? _path;
    byte[]? _previous;
    UnixFileMode? _previousMode;
    bool _existed;

    ArchiveContextExport()
    {
    }

    public static async Task<ArchiveContextExport> WriteAsync(string path, string json, CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidOperationException("The context export path has no directory.");
        if (!OperatingSystem.IsWindows() && !HasWriteMode(folder))
            throw new ArchiveContextExportException(path, ArchiveContextExportProblem.NotWritable,
                new IOException("The context export directory has no write permission."));

        var export = new ArchiveContextExport
        {
            _path = path,
            _existed = File.Exists(path),
            _previous = File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null,
            _previousMode = !OperatingSystem.IsWindows() && File.Exists(path) ? File.GetUnixFileMode(path) : null,
        };
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
            return export;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            IOException? cleanup = null;
            try
            {
                File.Delete(temporary);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                cleanup = new IOException("The temporary export file could not be removed.", failure);
            }
            var problem = e is UnauthorizedAccessException || e.HResult is 13 or 30
                ? ArchiveContextExportProblem.NotWritable
                : ArchiveContextExportProblem.Io;
            throw new ArchiveContextExportException(path, problem, cleanup is null ? e : new AggregateException(e, cleanup));
        }
    }

    public void Commit() => Forget();

    public async Task RollBackAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_path is null)
                return;
            if (_existed && _previous is not null)
                await RestoreAsync(_path, _previous, _previousMode, cancellationToken).ConfigureAwait(false);
            else
                File.Delete(_path);
            if (!OperatingSystem.IsWindows() && _previousMode is { } mode && File.Exists(_path))
                File.SetUnixFileMode(_path, mode);
        }
        finally
        {
            Forget();
        }
    }

    public void Dispose() => Forget();

    void Forget()
    {
        _path = null;
        _previous = null;
    }

    static bool HasWriteMode(string path)
    {
        if (OperatingSystem.IsWindows())
            return true;
        var mode = File.GetUnixFileMode(path);
        return mode.HasFlag(UnixFileMode.UserWrite)
            || mode.HasFlag(UnixFileMode.GroupWrite)
            || mode.HasFlag(UnixFileMode.OtherWrite);
    }

    static async Task RestoreAsync(string path, byte[] contents, UnixFileMode? mode, CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidOperationException("The context export path has no directory.");
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.rollback");
        await File.WriteAllBytesAsync(temporary, contents, cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows() && mode is { } unixMode)
            File.SetUnixFileMode(temporary, unixMode);
        File.Move(temporary, path, overwrite: true);
    }
}
