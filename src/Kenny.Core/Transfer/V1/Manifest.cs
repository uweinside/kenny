namespace Kenny.Core.Transfer.V1;

/// <summary>What a version 1 archive says about itself. Written last, so it describes the finished archive.</summary>
internal sealed record Manifest
{
    public required string Format { get; init; }
    public required int FormatVersion { get; init; }
    public required Guid ExportId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required SourceApplication Source { get; init; }
    public required ArchiveCompatibility Compatibility { get; init; }

    /// <summary>Always false in version 1: the archive is readable by anyone who has it.</summary>
    public required bool Encrypted { get; init; }
    public required IReadOnlyList<DataFile> Data { get; init; }
    public required FileTotals Originals { get; init; }
    public required FileTotals Derivatives { get; init; }
    public required FileTotals JobFiles { get; init; }
    public required IReadOnlyList<EmbeddingModel> EmbeddingModels { get; init; }
    public required ChecksumFile Checksums { get; init; }

    /// <summary>What Kenny deliberately leaves out, in words.</summary>
    public required IReadOnlyList<string> Excluded { get; init; }
}

internal sealed record SourceApplication
{
    public required string Name { get; init; }
    public required string Version { get; init; }
}

internal sealed record ArchiveCompatibility
{
    /// <summary>The oldest format version whose readers understand this archive.</summary>
    public required int MinimumReaderVersion { get; init; }

    /// <summary>Features a reader must know to restore the archive without loss. A reader refuses unknown ones.</summary>
    public required IReadOnlyList<string> RequiredCapabilities { get; init; }
}

internal sealed record DataFile
{
    public required string Path { get; init; }
    public required long Records { get; init; }
    public required long Bytes { get; init; }
    public required string Sha256 { get; init; }
}

internal sealed record FileTotals
{
    public required long Files { get; init; }
    public required long Bytes { get; init; }
}

internal sealed record EmbeddingModel
{
    public required string Model { get; init; }
    public required int Dimensions { get; init; }
    public required long Records { get; init; }
}

internal sealed record ChecksumFile
{
    public required string Path { get; init; }
    public required long Files { get; init; }
    public required string Sha256 { get; init; }
}
