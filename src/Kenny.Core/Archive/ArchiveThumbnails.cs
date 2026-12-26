using System.Security.Cryptography;
using System.Text;
using ImageMagick;

namespace Kenny.Core.Archive;

/// <summary>Private, regenerable research thumbnails, keyed by their verified source preview.</summary>
public sealed class ArchiveThumbnails(ArchiveBlobStore blobs)
{
    const int DigestSize = 32;
    const int MaximumFileSize = 2 * 1024 * 1024;
    static readonly UnixFileMode s_privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    static readonly SemaphoreSlim[] s_locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    static readonly SemaphoreSlim s_generation = new(2, 2);

    /// <summary>Reads or generates a thumbnail. The source must be an authorized preview's digest.</summary>
    public async Task<byte[]> GetAsync(string sourceDigest, CancellationToken cancellationToken)
    {
        ValidateDigest(sourceDigest);
        var path = Path.Combine(blobs.ThumbnailFolder(), sourceDigest);
        if (await ReadAsync(path, sourceDigest, cancellationToken).ConfigureAwait(false) is { } cached)
            return cached;

        var gate = s_locks[Convert.ToInt32(sourceDigest[..2], 16) % s_locks.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await ReadAsync(path, sourceDigest, cancellationToken).ConfigureAwait(false) is { } existing)
                return existing;
            await s_generation.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var source = await blobs.OpenDerivativeAsync(sourceDigest, cancellationToken).ConfigureAwait(false);
                var image = await Task.Run(() => Resize(source, cancellationToken), cancellationToken).ConfigureAwait(false);
                await PublishAsync(path, sourceDigest, image, cancellationToken).ConfigureAwait(false);
                return image;
            }
            finally
            {
                s_generation.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal bool Exists(string sourceDigest)
    {
        ValidateDigest(sourceDigest);
        var path = Path.Combine(blobs.ThumbnailFolder(), sourceDigest);
        try
        {
            using var stream = ArchiveBlobStore.ReadFile(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    static byte[] Resize(Stream source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var image = new MagickImage(source);
        image.AutoOrient();
        image.Thumbnail(new MagickGeometry(240, 320) { Greater = true });
        image.Strip();
        image.Quality = 80;
        cancellationToken.ThrowIfCancellationRequested();
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    static async Task<byte[]?> ReadAsync(string path, string sourceDigest, CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = ArchiveBlobStore.ReadFile(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length is <= DigestSize or > MaximumFileSize)
                throw new InvalidDataException("Invalid archive thumbnail length.");
            var data = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            var bytes = data[DigestSize..];
            if (!CryptographicOperations.FixedTimeEquals(data.AsSpan(0, DigestSize), Digest(sourceDigest, bytes)))
                throw new InvalidDataException("Archive thumbnail failed integrity verification.");
            return bytes;
        }
    }

    static async Task PublishAsync(string path, string sourceDigest, byte[] bytes, CancellationToken cancellationToken)
    {
        if (bytes.Length == 0 || bytes.Length + DigestSize > MaximumFileSize)
            throw new InvalidDataException("Invalid generated archive thumbnail length.");
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidDataException("Invalid thumbnail path.");
        var temp = Path.Combine(folder, $".tmp-{Guid.NewGuid():N}");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = s_privateFile;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(Digest(sourceDigest, bytes), cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    static byte[] Digest(string sourceDigest, byte[] bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes(sourceDigest));
        hash.AppendData(bytes);
        return hash.GetHashAndReset();
    }

    static void ValidateDigest(string sourceDigest)
    {
        ArgumentNullException.ThrowIfNull(sourceDigest);
        if (sourceDigest.Length != 64 || !sourceDigest.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("Expected a lowercase SHA-256.", nameof(sourceDigest));
    }
}
