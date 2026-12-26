using ImageMagick;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.FakeScanner;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kenny.Tests.Archive;

public sealed class ArchiveThumbnailsTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Concurrent_requests_share_a_small_private_thumbnail_that_survives_restart()
    {
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var source = FakePages.Jpeg(1, 150, "RGB24");
        using var input = new MemoryStream(source);
        var digest = await blobs.StoreDerivativeAsync(input, Ct);
        var thumbnails = new ArchiveThumbnails(blobs);
        var other = new ArchiveThumbnails(new ArchiveBlobStore(folder.Path));

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(index => (index % 2 == 0 ? thumbnails : other).GetAsync(digest, Ct)));
        Assert.All(results, result => Assert.Equal(results[0], result));
        using var image = new MagickImage(results[0]);
        Assert.InRange(image.Width, 1u, 240u);
        Assert.InRange(image.Height, 1u, 320u);
        Assert.True(results[0].Length < source.Length / 3);

        var cacheFolder = Path.Combine(folder.Path, "thumbnails-v1");
        var cacheFile = Assert.Single(Directory.GetFiles(cacheFolder));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(cacheFile));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(cacheFolder));
        }
        File.Delete(Path.Combine(folder.Path, "derivatives", digest));
        var restarted = new ArchiveThumbnails(new ArchiveBlobStore(folder.Path));
        Assert.Equal(results[0], await restarted.GetAsync(digest, Ct));
    }

    [Fact]
    public async Task A_corrupted_thumbnail_is_not_served_and_a_missing_cache_is_regenerated()
    {
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        using var input = new MemoryStream(FakePages.Jpeg(1, 75, "RGB24"));
        var digest = await blobs.StoreDerivativeAsync(input, Ct);
        var thumbnails = new ArchiveThumbnails(blobs);
        var original = await thumbnails.GetAsync(digest, Ct);
        var cache = Path.Combine(folder.Path, "thumbnails-v1", digest);
        var damaged = await File.ReadAllBytesAsync(cache, Ct);
        damaged[^1] ^= 1;
        await File.WriteAllBytesAsync(cache, damaged, Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => thumbnails.GetAsync(digest, Ct));
        File.Delete(cache);
        Assert.Equal(original, await thumbnails.GetAsync(digest, Ct));
    }

    [Fact]
    public async Task A_corrupted_source_cannot_produce_a_thumbnail()
    {
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        using var input = new MemoryStream(FakePages.Jpeg(1, 75, "RGB24"));
        var digest = await blobs.StoreDerivativeAsync(input, Ct);
        await File.WriteAllBytesAsync(Path.Combine(folder.Path, "derivatives", digest), "damaged"u8.ToArray(), Ct);
        var thumbnails = new ArchiveThumbnails(blobs);

        await Assert.ThrowsAsync<InvalidDataException>(() => thumbnails.GetAsync(digest, Ct));
        Assert.Empty(Directory.GetFiles(Path.Combine(folder.Path, "thumbnails-v1")));
    }

    [Fact]
    public async Task Thumbnail_respects_orientation_before_removing_metadata()
    {
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        using var source = new MagickImage(MagickColors.White, 80, 120);
        var profile = new ExifProfile();
        profile.SetValue(ExifTag.Orientation, (ushort)Orientation.RightTop);
        source.SetProfile(profile);
        source.Orientation = Orientation.RightTop;
        using var input = new MemoryStream(source.ToByteArray(MagickFormat.Jpeg));
        using (var verified = new MagickImage(input))
            Assert.Equal(Orientation.RightTop, verified.Orientation);
        input.Position = 0;
        var digest = await blobs.StoreDerivativeAsync(input, Ct);

        var bytes = await new ArchiveThumbnails(blobs).GetAsync(digest, Ct);
        using var thumbnail = new MagickImage(bytes);
        Assert.Equal(120u, thumbnail.Width);
        Assert.Equal(80u, thumbnail.Height);
    }

    [Fact]
    public async Task Warming_finds_existing_and_new_selected_previews()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var thumbnails = new ArchiveThumbnails(blobs);
        using var warmer = new ArchiveThumbnailWarmer(database, blobs, thumbnails, TimeProvider.System, new Kenny.Core.Maintenance.OperationGate(),
            NullLogger<ArchiveThumbnailWarmer>.Instance);
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = "synthetic",
                NormalizedUsername = "SYNTHETIC",
                DisplayName = "Synthetic",
                SecurityStamp = "test",
            });
            await db.SaveChangesAsync(Ct);
        }
        var writer = new DocumentWriter(database, blobs, TimeProvider.System);
        await FileAsync(writer, 1);
        await warmer.WarmAsync(Ct);
        Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "thumbnails-v1")));

        await warmer.StartAsync(Ct);
        try
        {
            await FileAsync(writer, 2);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (Directory.GetFiles(Path.Combine(folder.Path, "thumbnails-v1"))
                .Count(path => Path.GetFileName(path).Length == 64) < 2)
                await Task.Delay(50, timeout.Token);
        }
        finally
        {
            await warmer.StopAsync(Ct);
        }
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder.Path, "thumbnails-v1")).Length);
        await warmer.WarmAsync(Ct);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder.Path, "thumbnails-v1")).Length);
        await using var verify = database.CreateDbContext();
        Assert.Equal(2, await verify.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Hosted_warming_retries_an_interrupted_thumbnail_after_maintenance()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var thumbnails = new ArchiveThumbnails(blobs);
        var gate = new OperationGate();
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var warmer = new ArchiveThumbnailWarmer(database, blobs, thumbnails, TimeProvider.System, gate,
            NullLogger<ArchiveThumbnailWarmer>.Instance, GenerateAsync);
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = "synthetic",
                NormalizedUsername = "SYNTHETIC",
                DisplayName = "Synthetic",
                SecurityStamp = "test",
            });
            await db.SaveChangesAsync(Ct);
        }
        await FileAsync(new DocumentWriter(database, blobs, TimeProvider.System), 1);
        // The first sweep must retry the preview itself, not consume a duplicate filing notification.
        Assert.True(blobs.TryTakeThumbnail(out _));

        await warmer.StartAsync(Ct);
        try
        {
            var digest = await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            using (var maintenance = await gate.BeginMaintenanceAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct))
            {
                Assert.NotNull(maintenance);
                Assert.False(published.Task.IsCompleted);
                Assert.False(thumbnails.Exists(digest));
            }
            await published.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.True(thumbnails.Exists(digest));
        }
        finally
        {
            await warmer.StopAsync(Ct);
        }

        async Task<byte[]> GenerateAsync(string digest, CancellationToken cancellationToken)
        {
            if (started.TrySetResult(digest))
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(cancellationToken);
            var image = await thumbnails.GetAsync(digest, cancellationToken);
            published.SetResult();
            return image;
        }
    }

    [Fact]
    public async Task Warming_continues_after_a_damaged_preview()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var thumbnails = new ArchiveThumbnails(blobs);
        using var warmer = new ArchiveThumbnailWarmer(database, blobs, thumbnails, TimeProvider.System, new Kenny.Core.Maintenance.OperationGate(),
            NullLogger<ArchiveThumbnailWarmer>.Instance);
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = "synthetic",
                NormalizedUsername = "SYNTHETIC",
                DisplayName = "Synthetic",
                SecurityStamp = "test",
            });
            await db.SaveChangesAsync(Ct);
        }
        var writer = new DocumentWriter(database, blobs, TimeProvider.System);
        var damagedId = await FileAsync(writer, 1);
        await FileAsync(writer, 2);
        await using (var db = database.CreateDbContext())
        {
            var digest = await db.Set<DocumentAsset>()
                .Where(a => a.DocumentId == damagedId && a.Kind == DocumentAssetKind.Preview)
                .Select(a => a.Sha256).SingleAsync(Ct);
            await File.WriteAllBytesAsync(Path.Combine(folder.Path, "derivatives", digest), "damaged"u8.ToArray(), Ct);
        }

        await warmer.WarmAsync(Ct);
        Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "thumbnails-v1")));
    }

    static async Task<Guid> FileAsync(DocumentWriter writer, int number)
    {
        using var original = new MemoryStream("Synthetic original"u8.ToArray());
        using var preview = new MemoryStream(FakePages.Jpeg(number, 75, "RGB24"));
        return await writer.FileAsync(new DocumentFiling(
            new("test", number.ToString(System.Globalization.CultureInfo.InvariantCulture), 1),
            42, "Synthetic", [new(1, 1, [])],
            [
                new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)]),
                new(DocumentAssetKind.Preview, "image/jpeg", preview, [new(1, 1)]),
            ]), Ct);
    }
}
