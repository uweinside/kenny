using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Kenny.Core.Transfer.V1;

namespace Kenny.Core.Transfer;

/// <summary>
/// Writes one portable archive in a single pass. Every entry is hashed on its way out; the checksum list is collected
/// in a file beside the archive, so memory does not grow with the content.
/// </summary>
internal sealed class ArchiveWriter : IAsyncDisposable
{
    const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    // A regular file, readable and writable by its owner, in the Unix half of the ZIP attributes.
    const int EntryAttributes = unchecked((int)0x81800000);
    const int BufferSize = 128 * 1024;

    readonly FileStream _file;
    readonly FileStream _checksums;
    readonly DateTimeOffset _created;
    readonly ArrayBufferWriter<byte> _line = new();
    ZipArchive? _zip;
    long _entries;

    ArchiveWriter(FileStream file, FileStream checksums, ZipArchive zip, DateTimeOffset created)
    {
        _file = file;
        _checksums = checksums;
        _zip = zip;
        _created = created;
    }

    public static async Task<ArchiveWriter> CreateAsync(string path, DateTimeOffset created, CancellationToken cancellationToken)
    {
        var file = OpenPrivate(path);
        FileStream? checksums = null;
        try
        {
            checksums = OpenPrivate(path + ".checksums", FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            var zip = await ZipArchive.CreateAsync(file, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            return new ArchiveWriter(file, checksums, zip, created);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            if (checksums is not null)
                await checksums.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Writes one JSON record per line.</summary>
    public async Task<DataFile> WriteRecordsAsync<T>(string path, IAsyncEnumerable<T> records, CompressionLevel compression,
        CancellationToken cancellationToken)
    {
        long count = 0;
        var (sha256, bytes) = await WriteFileAsync(path, compression, async output =>
        {
            await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                _line.ResetWrittenCount();
                await using (var json = new Utf8JsonWriter(_line, new JsonWriterOptions { Encoder = ArchiveFormat.Strict.Encoder }))
                    JsonSerializer.Serialize(json, record, ArchiveFormat.Strict);
                if (_line.WrittenCount > ArchiveFormat.MaxRecordBytes)
                    throw new TransferException(TransferProblem.TooLarge, $"{path}, record {count + 1}");
                _line.Write("\n"u8);
                await output.WriteAsync(_line.WrittenMemory, cancellationToken).ConfigureAwait(false);
                count++;
            }
        }, cancellationToken).ConfigureAwait(false);
        return new DataFile { Path = path, Records = count, Bytes = bytes, Sha256 = sha256 };
    }

    /// <summary>Writes one entry and lists its checksum; returns the hash and size of what was written.</summary>
    public async Task<(string Sha256, long Bytes)> WriteFileAsync(string path, CompressionLevel compression,
        Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        var (sha256, bytes) = await WriteEntryAsync(path, compression, write, cancellationToken).ConfigureAwait(false);
        await _checksums.WriteAsync(Encoding.UTF8.GetBytes($"{sha256}  {path}\n"), cancellationToken).ConfigureAwait(false);
        _entries++;
        return (sha256, bytes);
    }

    /// <summary>Adds the checksum list and the manifest, which describes everything before it, and closes the archive.</summary>
    public async Task CompleteAsync(Func<ChecksumFile, Manifest> describe, CancellationToken cancellationToken)
    {
        await _checksums.FlushAsync(cancellationToken).ConfigureAwait(false);
        _checksums.Position = 0;
        var (sha256, _) = await WriteEntryAsync(ArchiveFormat.Checksums, CompressionLevel.Fastest,
            output => _checksums.CopyToAsync(output, cancellationToken), cancellationToken).ConfigureAwait(false);
        var manifest = describe(new ChecksumFile { Path = ArchiveFormat.Checksums, Files = _entries, Sha256 = sha256 });
        await WriteEntryAsync(ArchiveFormat.Manifest, CompressionLevel.Optimal,
            output => JsonSerializer.SerializeAsync(output, manifest, ArchiveFormat.Indented, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        await CloseAsync().ConfigureAwait(false);
        await _file.FlushAsync(cancellationToken).ConfigureAwait(false);
        _file.Flush(flushToDisk: true);
    }

    async Task<(string Sha256, long Bytes)> WriteEntryAsync(string path, CompressionLevel compression, Func<Stream, Task> write,
        CancellationToken cancellationToken)
    {
        var zip = _zip ?? throw new InvalidOperationException("The archive is already complete.");
        var entry = zip.CreateEntry(path, compression);
        entry.LastWriteTime = _created;
        entry.ExternalAttributes = EntryAttributes;
        var output = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (output.ConfigureAwait(false))
        {
            using var hashed = new HashingStream(output);
            await write(hashed).ConfigureAwait(false);
            return (hashed.Finish(), hashed.Count);
        }
    }

    async Task CloseAsync()
    {
        var zip = _zip;
        _zip = null;
        if (zip is not null)
            await zip.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Releases the files. An archive that was not completed has no manifest, and the caller deletes it.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            await _checksums.DisposeAsync().ConfigureAwait(false);
            await _file.DisposeAsync().ConfigureAwait(false);
        }
    }

    static FileStream OpenPrivate(string path, FileOptions options = FileOptions.Asynchronous)
    {
        var file = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = options,
            BufferSize = BufferSize,
        };
        if (!OperatingSystem.IsWindows())
            file.UnixCreateMode = PrivateFile;
        return new FileStream(path, file);
    }
}
