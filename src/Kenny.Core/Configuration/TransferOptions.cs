namespace Kenny.Core.Configuration;

/// <summary>Where portable exports and uploads wait, and the limits an uploaded archive must respect.</summary>
public sealed class TransferOptions
{
    /// <summary>The private folder for exports and uploaded archives. It needs room for a copy of the whole archive.</summary>
    public string Folder { get; set; } = "/data/transfer";

    /// <summary>Finished exports and uploaded archives are deleted after this many hours.</summary>
    public int RetentionHours { get; set; } = 72;

    /// <summary>Largest accepted archive, both as a file and with everything unpacked, in GiB.</summary>
    public int MaxArchiveGb { get; set; } = 2048;

    /// <summary>Most files accepted in one archive. Kenny keeps the list of them in memory while it reads the archive.</summary>
    public int MaxFiles { get; set; } = 1_000_000;
}
