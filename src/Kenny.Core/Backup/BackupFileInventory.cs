using System.Security.Cryptography;

namespace Kenny.Core.Backup;

/// <summary>Creates and verifies a private backup package file inventory.</summary>
public static class BackupFileInventory
{
    /// <summary>Hashes every regular file below <paramref name="root"/>, refusing links and special files.</summary>
    public static async Task<IReadOnlyList<BackupFileHash>> HashAsync(string root,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var fullRoot = Path.GetFullPath(root);
        var files = new List<BackupFileHash>();
        foreach (var path in Directory.EnumerateFileSystemEntries(fullRoot, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(fullRoot, path).Replace(Path.DirectorySeparatorChar, '/');
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
                throw new BackupVerificationException($"Backup package contains a link: {relative}.");
            if (Directory.Exists(path))
                continue;
            if (!File.Exists(path))
                throw new BackupVerificationException($"Backup package contains a special file: {relative}.");
            await using var stream = File.OpenRead(path);
            var length = stream.Length;
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false));
            files.Add(new(relative, length, hash));
        }
        return files;
    }

    /// <summary>Rechecks an expected inventory and rejects missing, extra or mismatched regular files.</summary>
    public static async Task VerifyAsync(string root, IReadOnlyList<BackupFileHash> expected,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(expected);
        var actual = await HashAsync(root, cancellationToken).ConfigureAwait(false);
        var expectedPaths = expected.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var actualPaths = actual.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        foreach (var pair in expectedPaths)
        {
            if (!actualPaths.TryGetValue(pair.Key, out var found))
                throw new BackupVerificationException($"Missing backup file: {pair.Key}.");
            if (found.Length != pair.Value.Length
                || !StringComparer.Ordinal.Equals(found.Sha256, pair.Value.Sha256))
                throw new BackupVerificationException($"Backup file hash mismatch: {pair.Key}.");
        }
        foreach (var extra in actualPaths.Keys.Where(path => !expectedPaths.ContainsKey(path)))
            throw new BackupVerificationException($"Unexpected backup file: {extra}.");
    }
}
