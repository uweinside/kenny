namespace Kenny.Core.Backup;

/// <summary>One regular file in a backup package and its lowercase SHA-256.</summary>
public sealed record BackupFileHash(string Path, long Length, string Sha256);
