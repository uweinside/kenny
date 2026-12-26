using System.Security.Cryptography;
using Kenny.Core.Archive;

namespace Kenny.Tests.Archive;

public sealed class ArchiveBlobStoreTests : IDisposable
{
    const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    readonly TempFolder _temp = new();

    static CancellationToken Ct => TestContext.Current.CancellationToken;
    string Root => Path.Combine(_temp.Path, "archive");
    string Originals => Path.Combine(Root, "originals");
    string OriginalPath => Path.Combine(Originals, AbcSha256);

    [Fact]
    public async Task Original_round_trips_exact_bytes_by_sha256()
    {
        var store = new ArchiveBlobStore(Root);
        using var source = new MemoryStream("xabc"u8.ToArray());
        source.Position = 1;

        var sha256 = await store.StoreOriginalAsync(source, Ct);

        Assert.Equal(AbcSha256, sha256);
        Assert.Equal(source.Length, source.Position);
        await AssertBytesAsync(await store.OpenOriginalAsync(sha256, Ct), "abc"u8.ToArray());
    }

    [Fact]
    public async Task Overlapping_writers_reuse_the_published_blob_without_replacing_it()
    {
        var firstStore = new ArchiveBlobStore(Root);
        using var source = new PausedSource("abc"u8.ToArray(), 1);
        var first = firstStore.StoreOriginalAsync(source, Ct);
        Assert.Same(source.Paused, await Task.WhenAny(source.Paused, first).WaitAsync(Ct));

        try
        {
            Assert.Equal(AbcSha256, await StoreAbcAsync(new ArchiveBlobStore(Root)));
            File.SetLastWriteTimeUtc(OriginalPath, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var publishedTime = File.GetLastWriteTimeUtc(OriginalPath);
            source.Resume();

            Assert.Equal(AbcSha256, await first);
            Assert.Equal(publishedTime, File.GetLastWriteTimeUtc(OriginalPath));
            Assert.Equal(OriginalPath, Assert.Single(Directory.EnumerateFiles(Originals)));
            await AssertBytesAsync(await firstStore.OpenOriginalAsync(AbcSha256, Ct), "abc"u8.ToArray());
        }
        finally
        {
            source.Resume();
            await first;
        }
    }

    [Fact]
    public async Task A_corrupted_original_is_neither_served_nor_replaced_on_retry()
    {
        var store = new ArchiveBlobStore(Root);
        await StoreAbcAsync(store);
        var damaged = "abd"u8.ToArray();
        await File.WriteAllBytesAsync(OriginalPath, damaged, Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenOriginalAsync(AbcSha256, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => StoreAbcAsync(store));

        Assert.Equal(damaged, await File.ReadAllBytesAsync(OriginalPath, Ct));
        Assert.Equal(OriginalPath, Assert.Single(Directory.EnumerateFiles(Originals)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_interrupted_write_is_not_visible_and_can_be_retried(bool cancel)
    {
        var store = new ArchiveBlobStore(Root);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        const int firstChunkSize = 64 * 1024;
        var bytes = new byte[firstChunkSize + 1];
        bytes[^1] = 42;
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var source = new PausedSource(bytes, firstChunkSize);
        var write = store.StoreOriginalAsync(source, cancellation.Token);
        Assert.Same(source.Paused, await Task.WhenAny(source.Paused, write).WaitAsync(Ct));
        try
        {
            var staged = new FileInfo(Assert.Single(Directory.EnumerateFiles(Originals)));
            Assert.StartsWith(".tmp-", staged.Name, StringComparison.Ordinal);
            Assert.Equal(firstChunkSize, staged.Length);
            await Assert.ThrowsAsync<FileNotFoundException>(() => store.OpenOriginalAsync(sha256, Ct));
        }
        finally
        {
            if (cancel)
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            }
            else
            {
                source.Fail();
                await Assert.ThrowsAsync<IOException>(() => write);
            }
        }
        Assert.Empty(Directory.EnumerateFiles(Originals));

        var abandoned = Path.Combine(Originals, ".tmp-abandoned");
        await File.WriteAllBytesAsync(abandoned, "a"u8.ToArray(), Ct);
        var restarted = new ArchiveBlobStore(Root);
        using var retry = new MemoryStream(bytes, writable: false);

        Assert.Equal(sha256, await restarted.StoreOriginalAsync(retry, Ct));
        await AssertBytesAsync(await restarted.OpenOriginalAsync(sha256, Ct), bytes);
        Assert.Equal("a"u8.ToArray(), await File.ReadAllBytesAsync(abandoned, Ct));
    }

    [Fact]
    public async Task Original_and_derivative_with_the_same_digest_are_independent()
    {
        var store = new ArchiveBlobStore(Root);
        Assert.Equal(AbcSha256, await StoreAbcAsync(store));
        using var source = new MemoryStream("abc"u8.ToArray());
        Assert.Equal(AbcSha256, await store.StoreDerivativeAsync(source, Ct));

        File.Delete(OriginalPath);

        await AssertBytesAsync(await store.OpenDerivativeAsync(AbcSha256, Ct), "abc"u8.ToArray());
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.OpenOriginalAsync(AbcSha256, Ct));
    }

    [Fact]
    public async Task Newly_created_archive_directories_and_files_are_private()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        if (OperatingSystem.IsWindows())
            return; // Tells the analyser what SkipWhen already ensures.
        await StoreAbcAsync(new ArchiveBlobStore(Root));

        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode privateDirectory = privateFile | UnixFileMode.UserExecute;
        Assert.Equal(privateDirectory, File.GetUnixFileMode(Root));
        Assert.Equal(privateDirectory, File.GetUnixFileMode(Originals));
        Assert.Equal(privateFile, File.GetUnixFileMode(OriginalPath));
    }

    [Fact]
    public async Task An_existing_nonprivate_directory_is_refused_before_writing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        if (OperatingSystem.IsWindows())
            return; // Tells the analyser what SkipWhen already ensures.
        Directory.CreateDirectory(Root);
        File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);

        await Assert.ThrowsAsync<IOException>(() => StoreAbcAsync(new ArchiveBlobStore(Root)));

        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Theory]
    [InlineData("../originals")]
    [InlineData(AbcSha256 + "\n")]
    public async Task A_key_that_is_not_a_canonical_digest_is_refused(string key)
    {
        var store = new ArchiveBlobStore(Root);
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenOriginalAsync(key, Ct));
    }

    static async Task<string> StoreAbcAsync(ArchiveBlobStore store)
    {
        using var source = new MemoryStream("abc"u8.ToArray());
        return await store.StoreOriginalAsync(source, Ct);
    }

    static async Task AssertBytesAsync(Stream stream, byte[] expected)
    {
        await using (stream)
        {
            Assert.False(stream.CanWrite);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            Assert.Equal(expected, copy.ToArray());
        }
    }

    public void Dispose() => _temp.Dispose();

    sealed class PausedSource(byte[] bytes, int firstChunkSize) : MemoryStream(bytes, writable: false)
    {
        readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _reads;

        public override bool CanSeek => false;
        public Task Paused => _paused.Task;
        public void Resume() => _resume.TrySetResult();
        public void Fail() => _resume.SetException(new IOException("Synthetic read failure."));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            switch (_reads++)
            {
                case 0:
                    return await base.ReadAsync(buffer[..Math.Min(buffer.Length, firstChunkSize)], cancellationToken);
                case 1:
                    _paused.SetResult();
                    await _resume.Task.WaitAsync(cancellationToken);
                    break;
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
