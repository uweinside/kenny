using System.Text.Json;

namespace Kenny.Core.Backup;

/// <summary>Reads and writes the versioned backup manifest JSON.</summary>
public static class BackupManifestJson
{
    const string ManifestName = "backup-manifest.json";

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    /// <summary>The stable manifest file name.</summary>
    public static string FileName => ManifestName;

    /// <summary>Writes a manifest with private file permissions where supported.</summary>
    public static async Task WriteAsync(string folder, BackupManifest manifest,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(manifest);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        var path = Path.Combine(folder, ManifestName);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>Reads and validates a manifest's basic format fields.</summary>
    public static async Task<BackupManifest> ReadAsync(string folder,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var path = Path.Combine(folder, ManifestName);
        if (!File.Exists(path))
            throw new BackupVerificationException($"Missing recovery file: {ManifestName}.");
        await using var stream = File.OpenRead(path);
        var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream,
            Json, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
            throw new BackupVerificationException("The backup manifest is empty.");
        if (manifest.FormatVersion != 1)
            throw new BackupVerificationException($"Unsupported backup manifest format: {manifest.FormatVersion}.");
        return manifest;
    }

    /// <summary>Verifies every inventoried regular file before a package is published.</summary>
    public static async Task VerifyAsync(string folder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var manifest = await ReadAsync(folder, cancellationToken).ConfigureAwait(false);
        var expected = manifest.Files.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var actual = (await BackupFileInventory.HashAsync(folder, cancellationToken).ConfigureAwait(false))
            .Where(entry => entry.Path != ManifestName)
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        foreach (var pair in expected)
        {
            if (!actual.TryGetValue(pair.Key, out var found))
                throw new BackupVerificationException($"Missing backup file: {pair.Key}.");
            if (found.Length != pair.Value.Length
                || !StringComparer.Ordinal.Equals(found.Sha256, pair.Value.Sha256))
                throw new BackupVerificationException($"Backup file hash mismatch: {pair.Key}.");
        }
        foreach (var extra in actual.Keys.Where(path => !expected.ContainsKey(path)))
            throw new BackupVerificationException($"Unexpected backup file: {extra}.");
    }
}
