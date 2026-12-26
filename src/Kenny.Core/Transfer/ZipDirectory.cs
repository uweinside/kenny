using System.Buffers.Binary;
using Kenny.Core.Configuration;

namespace Kenny.Core.Transfer;

/// <summary>
/// Walks the list of entries at the end of a ZIP file without keeping it. <see cref="System.IO.Compression.ZipArchive"/>
/// loads the whole list before anyone can count it, so a crafted one has to be refused before.
/// </summary>
internal static class ZipDirectory
{
    // PKWARE APPNOTE 4.3.12 to 4.3.16. ZipArchive finds the list in the same way.
    const uint EntrySignature = 0x02014b50;
    const uint EndSignature = 0x06054b50;
    const uint Zip64LocatorSignature = 0x07064b50;
    const uint Zip64EndSignature = 0x06064b50;
    const int EntrySize = 46;
    const int EndSize = 22;
    const int Zip64LocatorSize = 20;
    const int Zip64EndSize = 56;

    // More than any accepted name. On average names are much shorter; together they may not fill the memory either.
    const int MaxNameLength = 1024;
    const int AverageNameLength = 128;

    /// <summary>Refuses a file that is no ZIP file or has more entries than allowed.</summary>
    public static async Task CheckAsync(string path, TransferOptions limits, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, new FileStreamOptions { BufferSize = 128 * 1024, Options = FileOptions.Asynchronous });
        file.Position = await FindAsync(file, cancellationToken).ConfigureAwait(false);
        var header = new byte[EntrySize];
        long names = 0;
        for (var entries = 0; await ReadAsync(file, header, cancellationToken).ConfigureAwait(false) && Signature(header) == EntrySignature; entries++)
        {
            if (entries == limits.MaxFiles)
                throw new TransferException(TransferProblem.TooLarge);
            var name = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
            if (name > MaxNameLength)
                throw new TransferException(TransferProblem.Unsafe);
            if ((names += name) > limits.MaxFiles * (long)AverageNameLength)
                throw new TransferException(TransferProblem.TooLarge);
            var extra = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
            var comment = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
            file.Seek(name + extra + comment, SeekOrigin.Current);
        }
    }

    /// <summary>Where the list starts, from the record at the end of the file or from its ZIP64 counterpart.</summary>
    static async Task<long> FindAsync(FileStream file, CancellationToken cancellationToken)
    {
        var tail = new byte[Math.Min(file.Length, EndSize + ushort.MaxValue)];
        file.Position = file.Length - tail.Length;
        await file.ReadExactlyAsync(tail, cancellationToken).ConfigureAwait(false);
        var end = tail.Length - EndSize;
        while (end >= 0 && Signature(tail.AsSpan(end)) != EndSignature)
            end--;
        if (end < 0)
            throw new TransferException(TransferProblem.Damaged);
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 4));
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        long start = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        if (disk != ushort.MaxValue && entries != ushort.MaxValue && start != uint.MaxValue)
            return start;

        var locator = new byte[Zip64LocatorSize];
        file.Position = Math.Max(0, file.Length - tail.Length + end - Zip64LocatorSize);
        if (!await ReadAsync(file, locator, cancellationToken).ConfigureAwait(false) || Signature(locator) != Zip64LocatorSignature)
            return start;
        file.Position = Offset(locator.AsSpan(8), file);
        var record = new byte[Zip64EndSize];
        if (!await ReadAsync(file, record, cancellationToken).ConfigureAwait(false) || Signature(record) != Zip64EndSignature)
            throw new TransferException(TransferProblem.Damaged);
        return Offset(record.AsSpan(48), file);
    }

    static long Offset(ReadOnlySpan<byte> bytes, FileStream file) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes) is var offset && offset <= (ulong)file.Length
            ? (long)offset : throw new TransferException(TransferProblem.Damaged);

    static uint Signature(ReadOnlySpan<byte> record) => BinaryPrimitives.ReadUInt32LittleEndian(record);

    static async Task<bool> ReadAsync(FileStream file, byte[] record, CancellationToken cancellationToken) =>
        await file.ReadAtLeastAsync(record, record.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) == record.Length;
}
