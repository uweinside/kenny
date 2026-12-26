using System.Buffers;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kenny.Core.Configuration;
using Kenny.Core.Transfer.V1;

namespace Kenny.Core.Transfer;

/// <summary>
/// Reads an untrusted portable archive. Opening it checks every entry's name, type and declared size and the manifest
/// and checksum list, before any content is used. Content is checked against its checksum while it is read; .NET never
/// returns more bytes than an entry declares, so the sizes added up here are the most an archive can expand to.
/// </summary>
internal sealed class ArchiveReader : IAsyncDisposable
{
    const int BufferSize = 128 * 1024;
    // The file type bits of the Unix half of the ZIP attributes.
    const int TypeMask = 0xF000;
    const int RegularFile = 0x8000;
    const int Folder = 0x4000;

    // A document has a few files, and a few keys for each: pages, texts, assets, vectors, costs.
    const int KeysPerFile = 10;

    readonly ZipArchive _zip;
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    readonly SortedSet<string> _unknown = new(StringComparer.Ordinal);

    ArchiveReader(ZipArchive zip, TransferOptions limits)
    {
        _zip = zip;
        MaxKeys = limits.MaxFiles * (long)KeysPerFile;
    }

    /// <summary>How many IDs and names a reader may keep to check references and uniqueness.</summary>
    public long MaxKeys { get; }

    /// <summary>The size of the record that <see cref="ReadRecordsAsync"/> returned last.</summary>
    public long RecordBytes { get; private set; }

    /// <summary>The manifest in the current shape.</summary>
    public Manifest Manifest { get; private set; } = null!; // Set by OpenAsync before the reader is returned.

    /// <summary>The digest of the manifest. It covers the checksum list, and so every byte that would be restored.</summary>
    public string Fingerprint { get; private set; } = "";

    /// <summary>Files, and data files with members, that a newer Kenny added and this one will not restore.</summary>
    public IReadOnlyCollection<string> Unknown => _unknown;

    /// <summary>Everything that is listed, apart from the manifest and the checksum list.</summary>
    public IEnumerable<string> Files => _entries.Where(e => e.Value.Digest is not null).Select(e => e.Key);

    public static async Task<ArchiveReader> OpenAsync(string path, TransferOptions limits, CancellationToken cancellationToken)
    {
        await ZipDirectory.CheckAsync(path, limits, cancellationToken).ConfigureAwait(false);
        ZipArchive zip;
        try
        {
            zip = await ZipFile.OpenReadAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new TransferException(TransferProblem.Damaged, innerException: exception);
        }
        var reader = new ArchiveReader(zip, limits);
        try
        {
            try
            {
                reader.ReadEntries(limits);
            }
            catch (InvalidDataException exception)
            {
                throw new TransferException(TransferProblem.Damaged, innerException: exception);
            }
            await reader.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadChecksumsAsync(cancellationToken).ConfigureAwait(false);
            reader.CheckParts();
            return reader;
        }
        catch
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public long Length(string path) => Find(path).Zip.Length;

    public bool Contains(string path) => _entries.TryGetValue(path, out var entry) && entry.Digest is not null;

    public string Sha256(string path) => Find(path).Digest?.ToString() ?? throw new TransferException(TransferProblem.Incomplete, path);

    /// <summary>Notes a listed file that is well-formed but means nothing to this Kenny.</summary>
    public void AddUnknown(string path) => _unknown.Add(path);

    /// <summary>
    /// Opens a file for one pass and checks its size and checksum after <paramref name="read"/> has consumed it. The
    /// caller must not make anything of the content visible before this returns.
    /// </summary>
    public async Task ReadFileAsync(string path, Func<Stream, Task> read, CancellationToken cancellationToken)
    {
        var entry = Find(path);
        await using var stream = await OpenEntryAsync(path, entry, cancellationToken).ConfigureAwait(false);
        using var hashed = new HashingStream(stream);
        try
        {
            await read(hashed).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new TransferException(TransferProblem.Damaged, path, exception);
        }
        Verify(path, entry, hashed);
    }

    /// <summary>Reads every listed file once and checks it. <paramref name="report"/> gets the bytes read and their total.</summary>
    public async Task CheckFilesAsync(Action<long, long> report, CancellationToken cancellationToken)
    {
        var total = Files.Sum(Length);
        long done = 0;
        foreach (var file in Files)
        {
            await ReadFileAsync(file, input => input.CopyToAsync(Stream.Null, BufferSize, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (ArchiveFormat.TryBlob(file, out _, out var sha256) && sha256 != Sha256(file))
                throw new TransferException(TransferProblem.Damaged, file);
            report(done += Length(file), total);
        }
    }

    /// <summary>
    /// Reads a data file record by record and checks its checksum at the end. Records older than the current format
    /// version would be brought up to date here, so that everything after this point knows only the current shape.
    /// </summary>
    public async IAsyncEnumerable<T> ReadRecordsAsync<T>(string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var expected = Manifest.Data.First(d => d.Path == path);
        var entry = Find(path);
        await using var stream = await OpenEntryAsync(path, entry, cancellationToken).ConfigureAwait(false);
        using var hashed = new HashingStream(stream);
        var pipe = PipeReader.Create(hashed, new StreamPipeReaderOptions(bufferSize: BufferSize, minimumReadSize: BufferSize / 2, leaveOpen: true));
        var options = ArchiveFormat.Strict;
        long records = 0;
        long searched = 0;
        try
        {
            while (true)
            {
                var result = await ReadAsync(pipe, path, cancellationToken).ConfigureAwait(false);
                var buffer = result.Buffer;
                while (buffer.Slice(searched).PositionOf((byte)'\n') is { } end)
                {
                    var line = buffer.Slice(0, end);
                    if (line.Length > ArchiveFormat.MaxRecordBytes)
                        throw new TransferException(TransferProblem.TooLarge, $"{path}, record {records + 1}");
                    buffer = buffer.Slice(buffer.GetPosition(1, end));
                    searched = 0;
                    records++;
                    RecordBytes = line.Length;
                    yield return Parse<T>(line, path, records, ref options);
                }
                // A long line arrives in pieces; do not search the same bytes again.
                searched = buffer.Length;
                if (searched > ArchiveFormat.MaxRecordBytes)
                    throw new TransferException(TransferProblem.TooLarge, $"{path}, record {records + 1}");
                pipe.AdvanceTo(buffer.Start, buffer.End);
                if (!result.IsCompleted)
                    continue;
                if (searched > 0)
                    throw new TransferException(TransferProblem.Damaged, path);
                break;
            }
        }
        finally
        {
            await pipe.CompleteAsync().ConfigureAwait(false);
        }
        Verify(path, entry, hashed);
        if (records != expected.Records)
            throw new TransferException(TransferProblem.Incomplete, path);
    }

    T Parse<T>(ReadOnlySequence<byte> line, string path, long record, ref JsonSerializerOptions options)
    {
        try
        {
            return Deserialize<T>(line, options);
        }
        catch (JsonException) when (options == ArchiveFormat.Strict)
        {
            // Either a newer Kenny added a member, which is fine to skip but not to hide, or the record is broken.
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new TransferException(TransferProblem.InvalidRecord, $"{path}, record {record}", exception);
        }
        try
        {
            var value = Deserialize<T>(line, ArchiveFormat.Tolerant);
            options = ArchiveFormat.Tolerant;
            _unknown.Add(path);
            return value;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new TransferException(TransferProblem.InvalidRecord, $"{path}, record {record}", exception);
        }
    }

    static T Deserialize<T>(ReadOnlySequence<byte> line, JsonSerializerOptions options)
    {
        var json = new Utf8JsonReader(line, new JsonReaderOptions { AllowMultipleValues = false });
        var value = JsonSerializer.Deserialize<T>(ref json, options) ?? throw new JsonException("The record is null.");
        return json.Read() ? throw new JsonException("The line has more than one value.") : value;
    }

    static async Task<ReadResult> ReadAsync(PipeReader pipe, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await pipe.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new TransferException(TransferProblem.Damaged, path, exception);
        }
    }

    void ReadEntries(TransferOptions limits)
    {
        var remaining = limits.MaxArchiveGb * (1L << 30);
        var ignoringCase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _zip.Entries)
        {
            var name = entry.FullName;
            var type = (entry.ExternalAttributes >> 16) & TypeMask;
            // Ordinary tools add empty folder entries when someone packs an extracted archive again.
            if (name.EndsWith('/') && entry.Length == 0 && type is 0 or Folder && ArchiveFormat.IsSafeName(name + "x"))
                continue;
            if (!ArchiveFormat.IsSafeName(name) || type is not (0 or RegularFile) || !ignoringCase.Add(name))
                throw new TransferException(TransferProblem.Unsafe);
            // Compared this way round, because a crafted size could overflow a sum.
            if (entry.Length > remaining)
                throw new TransferException(TransferProblem.TooLarge);
            remaining -= entry.Length;
            _entries.Add(name, new Entry(entry, null));
        }
    }

    async Task ReadManifestAsync(CancellationToken cancellationToken)
    {
        if (!_entries.TryGetValue(ArchiveFormat.Manifest, out var entry))
            throw new TransferException(TransferProblem.NotAnArchive);
        var bytes = await ReadSmallAsync(ArchiveFormat.Manifest, entry, cancellationToken).ConfigureAwait(false);
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes));

        // The envelope is the same in every version, so a newer archive gets a clear answer instead of a parse error.
        int version;
        try
        {
            using var envelope = JsonDocument.Parse(bytes);
            var root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format)
                || format.ValueKind != JsonValueKind.String || format.GetString() != ArchiveFormat.Name
                || !root.TryGetProperty("formatVersion", out var number) || !number.TryGetInt32(out version) || version < 1)
                throw new TransferException(TransferProblem.NotAnArchive);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new TransferException(TransferProblem.NotAnArchive, innerException: exception);
        }

        Manifest = version switch
        {
            1 => ReadManifest(bytes),
            // A future version gets its own case that maps its older neighbour's records to the current ones.
            _ => throw new TransferException(TransferProblem.NewerVersion, version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        if (Manifest.Compatibility.MinimumReaderVersion > ArchiveFormat.CurrentVersion)
            throw new TransferException(TransferProblem.NewerVersion,
                Manifest.Compatibility.MinimumReaderVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Version 1 defines no optional capability yet, so any required one is unknown.
        if (Manifest.Compatibility.RequiredCapabilities is [var capability, ..])
            throw new TransferException(TransferProblem.UnknownCapability, capability.Length > 64 ? capability[..64] : capability);
        if (Manifest.Encrypted)
            throw new TransferException(TransferProblem.UnknownCapability, "encryption");
    }

    Manifest ReadManifest(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<Manifest>(bytes, ArchiveFormat.Strict) ?? throw new JsonException("The manifest is null.");
        }
        catch (JsonException)
        {
            // As for records: unknown members are reported, anything else is a broken manifest.
        }
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(bytes, ArchiveFormat.Tolerant) ?? throw new JsonException("The manifest is null.");
            _unknown.Add(ArchiveFormat.Manifest);
            return manifest;
        }
        catch (JsonException exception)
        {
            throw new TransferException(TransferProblem.InvalidRecord, ArchiveFormat.Manifest, exception);
        }
    }

    async Task ReadChecksumsAsync(CancellationToken cancellationToken)
    {
        if (!_entries.TryGetValue(ArchiveFormat.Checksums, out var entry))
            throw new TransferException(TransferProblem.Incomplete, ArchiveFormat.Checksums);
        long listed = 0;
        await using var stream = await OpenEntryAsync(ArchiveFormat.Checksums, entry, cancellationToken).ConfigureAwait(false);
        using var hashed = new HashingStream(stream);
        try
        {
            using var lines = new StreamReader(hashed, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, BufferSize, leaveOpen: true);
            await foreach (var line in ReadLinesAsync(lines, cancellationToken).ConfigureAwait(false))
            {
                if (line.Length < 67 || line[64] != ' ' || line[65] != ' ' || !Sha256Digest.TryParse(line.AsSpan(0, 64), out var digest))
                    throw new TransferException(TransferProblem.Damaged, ArchiveFormat.Checksums);
                var path = line[66..];
                if (!_entries.TryGetValue(path, out var file))
                    throw new TransferException(TransferProblem.Incomplete, ArchiveFormat.IsSafeName(path) ? path : null);
                if (file.Digest is not null || path is ArchiveFormat.Manifest or ArchiveFormat.Checksums)
                    throw new TransferException(TransferProblem.Damaged, ArchiveFormat.Checksums);
                _entries[path] = file with { Digest = digest };
                listed++;
            }
        }
        catch (InvalidDataException exception)
        {
            throw new TransferException(TransferProblem.Damaged, ArchiveFormat.Checksums, exception);
        }
        if (hashed.Finish() != Manifest.Checksums.Sha256 || listed != Manifest.Checksums.Files)
            throw new TransferException(TransferProblem.Damaged, ArchiveFormat.Checksums);
        if (_entries.FirstOrDefault(e => e.Value.Digest is null && e.Key is not (ArchiveFormat.Manifest or ArchiveFormat.Checksums)) is { Key: { } extra })
            throw new TransferException(TransferProblem.Damaged, extra);
    }

    // A line holds a digest and a name of limited length. StreamReader.ReadLineAsync would collect one of any length first.
    static async IAsyncEnumerable<string> ReadLinesAsync(StreamReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[16 * 1024];
        var filled = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false)) > 0)
        {
            filled += read;
            var start = 0;
            while (Array.IndexOf(buffer, '\n', start, filled - start) is >= 0 and var end)
            {
                yield return new string(buffer, start, end - start);
                start = end + 1;
            }
            filled -= start;
            Array.Copy(buffer, start, buffer, 0, filled);
            if (filled == buffer.Length)
                throw new TransferException(TransferProblem.Damaged, ArchiveFormat.Checksums);
        }
        if (filled > 0)
            yield return new string(buffer, 0, filled);
    }

    void CheckParts()
    {
        if (Manifest.Data.Select(d => d.Path).Distinct(StringComparer.Ordinal).Count() != Manifest.Data.Count)
            throw new TransferException(TransferProblem.Damaged, ArchiveFormat.Manifest);
        foreach (var data in Manifest.Data)
        {
            if (!Contains(data.Path))
                throw new TransferException(TransferProblem.Incomplete, ArchiveFormat.IsSafeName(data.Path) ? data.Path : null);
            if (Sha256(data.Path) != data.Sha256 || Length(data.Path) != data.Bytes)
                throw new TransferException(TransferProblem.Damaged, data.Path);
            if (!DataFiles.All.Contains(data.Path))
                _unknown.Add(data.Path);
        }
        if (DataFiles.All.FirstOrDefault(path => Manifest.Data.All(d => d.Path != path)) is { } missing)
            throw new TransferException(TransferProblem.Incomplete, missing);
    }

    static async Task<byte[]> ReadSmallAsync(string path, Entry entry, CancellationToken cancellationToken)
    {
        if (entry.Zip.Length > ArchiveFormat.MaxManifestBytes)
            throw new TransferException(TransferProblem.TooLarge, path);
        await using var stream = await OpenEntryAsync(path, entry, cancellationToken).ConfigureAwait(false);
        using var bytes = new MemoryStream((int)entry.Zip.Length);
        try
        {
            await stream.CopyToAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new TransferException(TransferProblem.Damaged, path, exception);
        }
        return bytes.ToArray();
    }

    static async Task<Stream> OpenEntryAsync(string path, Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            return await entry.Zip.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new TransferException(TransferProblem.Damaged, path, exception);
        }
    }

    static void Verify(string path, Entry entry, HashingStream read)
    {
        if (read.Count != entry.Zip.Length || !Sha256Digest.TryParse(read.Finish(), out var actual) || actual != entry.Digest)
            throw new TransferException(TransferProblem.Damaged, path);
    }

    Entry Find(string path) =>
        _entries.TryGetValue(path, out var entry) ? entry : throw new TransferException(TransferProblem.Incomplete, path);

    public ValueTask DisposeAsync() => _zip.DisposeAsync();

    readonly record struct Entry(ZipArchiveEntry Zip, Sha256Digest? Digest);
}
