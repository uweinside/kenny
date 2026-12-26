using System.Text.Json;

namespace Kenny.Core.Transfer;

/// <summary>
/// Receives one archive in pieces, so that a dropped connection or a proxy's limits never cost more than a piece. The
/// length of the partial file is the only record of the progress. <see cref="TransferService"/> makes one change at a time.
/// </summary>
internal sealed class ArchiveUpload(TransferFolder folder, TimeProvider time)
{
    const string PartialName = "archive.part";
    const string ArchiveName = "archive.zip";
    const string InfoName = "upload.json";
    const int BufferSize = 128 * 1024;
    const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    UploadInfo? _current;

    /// <summary>The upload, with what has arrived so far.</summary>
    public UploadInfo? Current => Volatile.Read(ref _current);

    /// <summary>The complete archive.</summary>
    public string ArchivePath => Path.Combine(folder.Upload, ArchiveName);

    string PartialPath => Path.Combine(folder.Upload, PartialName);
    string InfoPath => Path.Combine(folder.Upload, InfoName);

    /// <summary>Finds an upload from before a restart.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        UploadInfo? info = null;
        if (File.Exists(InfoPath))
        {
            try
            {
                info = JsonSerializer.Deserialize<UploadInfo>(await File.ReadAllTextAsync(InfoPath, cancellationToken).ConfigureAwait(false));
            }
            catch (JsonException)
            {
                // Not written by Kenny; the upload starts over.
            }
        }
        // Kenny stopped between the last piece and the rename.
        if (info is not null && !File.Exists(ArchivePath) && File.Exists(PartialPath) && new FileInfo(PartialPath).Length == info.Bytes)
            File.Move(PartialPath, ArchivePath);
        var received = File.Exists(ArchivePath) ? new FileInfo(ArchivePath).Length : File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : -1;
        if (info is null || received < 0 || received > info.Bytes || received == info.Bytes != File.Exists(ArchivePath))
        {
            Discard();
            return;
        }
        Volatile.Write(ref _current, info with { Received = received });
    }

    /// <summary>Continues the upload of the same file, or starts a new one in place of any other.</summary>
    public async Task<UploadInfo> BeginAsync(string fileName, long bytes, long lastModified, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (bytes > folder.Limits.MaxArchiveGb * (1L << 30))
            throw new TransferException(TransferProblem.TooLarge);
        if (Find(fileName, bytes, lastModified) is { } current)
        {
            folder.RequireSpace(folder.Upload, bytes - current.Received);
            return current;
        }
        Discard();
        folder.RequireSpace(folder.Upload, bytes);
        var info = new UploadInfo(Guid.NewGuid(), Name(fileName), bytes, lastModified, time.GetUtcNow());
        await TransferFolder.WriteAsync(InfoPath, JsonSerializer.Serialize(info), cancellationToken).ConfigureAwait(false);
        await using (Open(FileMode.CreateNew))
        {
        }
        Volatile.Write(ref _current, info);
        return info;
    }

    /// <summary>The upload, if it is of this file.</summary>
    public UploadInfo? Find(string fileName, long bytes, long lastModified) =>
        Current is { } current && current.FileName == Name(fileName) && current.Bytes == bytes && current.LastModified == lastModified ? current : null;

    static string Name(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        return name.Length > 200 ? name[..200] : name;
    }

    /// <summary>
    /// Appends a piece that starts at <paramref name="offset"/>. Returns the upload with what is stored now; when that is
    /// not the end of the piece, the sender continues from there. Null when there is no such upload.
    /// </summary>
    public async Task<UploadInfo?> AppendAsync(Guid id, long offset, Stream piece, CancellationToken cancellationToken)
    {
        if (Current is not { } info || info.Id != id)
            return null;
        if (info.IsComplete || offset != info.Received)
            return info;
        var output = Open(FileMode.Open);
        try
        {
            // A write that failed can have left more in the file than was confirmed.
            output.SetLength(info.Received);
            output.Position = info.Received;
            var buffer = new byte[BufferSize];
            int read;
            while ((read = await piece.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (read > info.Bytes - output.Position)
                    throw new TransferException(TransferProblem.TooLarge);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // A piece that broke off keeps what arrived. The file says how much that is.
            try
            {
                output.Flush(flushToDisk: true);
                info = info with { Received = output.Length };
            }
            finally
            {
                await output.DisposeAsync().ConfigureAwait(false);
            }
            if (info.IsComplete)
                File.Move(PartialPath, ArchivePath);
            Volatile.Write(ref _current, info);
        }
        return info;
    }

    /// <summary>When something last arrived.</summary>
    public DateTimeOffset LastActivity =>
        new(File.GetLastWriteTimeUtc(File.Exists(ArchivePath) ? ArchivePath : PartialPath), TimeSpan.Zero);

    public void Discard()
    {
        Volatile.Write(ref _current, null);
        File.Delete(InfoPath);
        File.Delete(PartialPath);
        File.Delete(ArchivePath);
    }

    FileStream Open(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (mode == FileMode.CreateNew && !OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFile;
        return new FileStream(PartialPath, options);
    }
}
