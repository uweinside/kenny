namespace Kenny.Core.Backup;

/// <summary>Machine-verifiable inventory for one complete Kenny backup.</summary>
public sealed record BackupManifest(
    int FormatVersion,
    string KennyVersion,
    DateTimeOffset CreatedUtc,
    string PostgreSqlMajorVersion,
    string DatabaseDumpSha256,
    IReadOnlyList<BackupFileHash> Files);
