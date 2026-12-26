namespace Kenny.Core.Configuration;

/// <summary>Location of Kenny's private immutable archive blobs.</summary>
public sealed class ArchiveOptions
{
    /// <summary>The private root for immutable archive originals and derivatives.</summary>
    public string Folder { get; set; } = "/data/archive";
}
