namespace Kenny.Core.Transfer;

/// <summary>What a checked archive contains and what restoring it here would mean.</summary>
public sealed record ArchiveSummary
{
    /// <summary>Ties a restore to exactly the archive that was checked.</summary>
    public required string Fingerprint { get; init; }
    public required Guid ExportId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string KennyVersion { get; init; }
    public required int FormatVersion { get; init; }

    /// <summary>All documents, including those in the trash.</summary>
    public required long Documents { get; init; }
    public required long TrashedDocuments { get; init; }
    public required long Pages { get; init; }
    public required long Tags { get; init; }
    public required long Correspondents { get; init; }
    public required long Jobs { get; init; }

    /// <summary>Scans and uploads that are not filed yet.</summary>
    public required long OpenJobs { get; init; }
    public required long Files { get; init; }

    /// <summary>The size of the archive's files and data, unpacked.</summary>
    public required long Bytes { get; init; }

    /// <summary>The free space the restore needs, besides the uploaded archive itself.</summary>
    public required long RequiredBytes { get; init; }
    public required IReadOnlyList<ArchiveAccount> Accounts { get; init; }
    public required IReadOnlyList<ArchiveWarning> Warnings { get; init; }

    /// <summary>Why this Kenny cannot take the archive; empty when it can.</summary>
    public required IReadOnlyList<RestoreBlocker> Blockers { get; init; }
}

/// <summary>A person in the archive and whether an account with the same username is already here.</summary>
public sealed record ArchiveAccount(string Username, bool ExistsHere, bool WasAdmin);

/// <summary>Something the person should know before restoring.</summary>
public sealed record ArchiveWarning(ArchiveWarningKind Kind, string? Detail = null, long Count = 0);

public enum ArchiveWarningKind
{
    /// <summary>A newer Kenny added information that this one will leave out; the detail names the parts.</summary>
    UnknownContent,

    /// <summary>Nobody in the archive has the username of the administrator who restores it.</summary>
    YouOwnNothing,

    /// <summary>Accounts will be created without a password.</summary>
    AccountsNeedPassword,

    /// <summary>Accounts that were administrators will not be.</summary>
    AdministratorsLoseRole,

    /// <summary>Kenny will compute vectors for these documents, because the archive lacks some for the configured model.</summary>
    EmbeddingsRebuilt,

    /// <summary>A settings section is not valid here and stays as it is.</summary>
    SettingsNotAccepted,

    /// <summary>Scans or uploads that were running come back stopped.</summary>
    InterruptedJobs,
}

/// <summary>A reason why the archive cannot be restored here, with how much there is of it.</summary>
public sealed record RestoreBlocker(RestoreBlockerKind Kind, long Count);

public enum RestoreBlockerKind
{
    /// <summary>The count is the number of missing bytes.</summary>
    NotEnoughSpace,
    Documents,
    Jobs,
    Correspondents,
    Tags,
    CorrectionRules,
    DeletedDocuments,
    PaperlessImports,
    MaintenanceReviews,
    AiHistory,

    /// <summary>Folders with files of the archive's jobs are already here, although the database does not know them.</summary>
    JobFiles,
}
