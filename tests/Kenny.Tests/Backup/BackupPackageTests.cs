using System.Security.Cryptography;
using System.Text;
using Kenny.Core.Backup;

namespace Kenny.Tests.Backup;

public sealed class BackupPackageTests : IDisposable
{
    readonly TempFolder _temp = new();

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_complete_package_publishes_as_a_timestamped_folder()
    {
        var root = Path.Combine(_temp.Path, "nas");
        var destination = new LocalBackupDestination(root);
        await using var write = await destination.OpenAsync("2026-12-21T08-03-54Z", Ct);
        await using (var database = new MemoryStream("synthetic database dump"u8.ToArray()))
            await write.WriteFileAsync("database.dump", database, Ct);
        await using (var job = new MemoryStream("synthetic job"u8.ToArray()))
            await write.WriteFileAsync("jobs/one/review.json", job, Ct);
        await FileInventoryAsync(write, [
            ("database.dump", "synthetic database dump"),
            ("jobs/one/review.json", "synthetic job"),
        ]);

        await write.CompleteAsync(Ct);

        Assert.True(Directory.Exists(Path.Combine(root, "2026-12-21T08-03-54Z")));
        Assert.False(Directory.Exists(Path.Combine(root, ".2026-12-21T08-03-54Z.partial")));
    }

    [Fact]
    public async Task An_aborted_package_never_publishes()
    {
        var root = Path.Combine(_temp.Path, "nas");
        var destination = new LocalBackupDestination(root);
        await using var write = await destination.OpenAsync("2026-12-21T08-04-00Z", Ct);
        await write.AbortAsync(Ct);

        Assert.False(Directory.Exists(Path.Combine(root, "2026-12-21T08-04-00Z")));
        Assert.False(Directory.Exists(Path.Combine(root, ".2026-12-21T08-04-00Z.partial")));
    }

    [Fact]
    public async Task An_inventory_mismatch_refuses_publication()
    {
        var root = Path.Combine(_temp.Path, "nas");
        var destination = new LocalBackupDestination(root);
        await using var write = await destination.OpenAsync("2026-12-21T08-05-00Z", Ct);
        await using (var job = new MemoryStream("synthetic job"u8.ToArray()))
            await write.WriteFileAsync("jobs/one/review.json", job, Ct);

        var stagedManifest = new BackupManifest(
            1,
            "test",
            new DateTimeOffset(2026, 12, 21, 8, 5, 0, TimeSpan.Zero),
            "19",
            Convert.ToHexStringLower(SHA256.HashData("synthetic database dump"u8.ToArray())),
            [Hash("jobs/one/review.json", "different"u8.ToArray())]);
        await WriteManifestAsync(root, write.Name, stagedManifest);

        await Assert.ThrowsAsync<BackupVerificationException>(() => write.CompleteAsync(Ct));
        Assert.False(Directory.Exists(Path.Combine(root, "2026-12-21T08-05-00Z")));
    }

    [Fact]
    public async Task Unsafe_relative_paths_are_refused()
    {
        var destination = new LocalBackupDestination(Path.Combine(_temp.Path, "nas"));
        await using var write = await destination.OpenAsync("2026-12-21T08-06-00Z", Ct);
        await using var content = new MemoryStream("unsafe"u8.ToArray());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            write.WriteFileAsync("../outside", content, Ct));
    }

    async Task FileInventoryAsync(IBackupWrite write, IReadOnlyList<(string Path, string Text)> files)
    {
        var entries = files.Select(file =>
            Hash(file.Path, Encoding.UTF8.GetBytes(file.Text))).ToList();
        var databaseEntry = entries.Single(entry => entry.Path == "database.dump");
        var manifest = new BackupManifest(
            1,
            "test",
            new DateTimeOffset(2026, 12, 21, 8, 3, 54, TimeSpan.Zero),
            "19",
            databaseEntry.Sha256,
            entries);
        var staging = Path.Combine(_temp.Path, "nas", $".{write.Name}.partial");
        await BackupManifestJson.WriteAsync(staging, manifest, Ct);
    }

    static BackupFileHash Hash(string path, byte[] bytes) =>
        new(path, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    static async Task WriteManifestAsync(string root, string name, BackupManifest manifest)
    {
        var staging = Path.Combine(root, $".{name}.partial");
        await BackupManifestJson.WriteAsync(staging, manifest, Ct);
    }

    public void Dispose() => _temp.Dispose();
}
