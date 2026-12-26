using Kenny.Core.Documents;

namespace Kenny.Core.Transfer;

/// <summary>One stored file: originals and derivatives are separate namespaces, as in <see cref="Archive.ArchiveBlobStore"/>.</summary>
internal readonly record struct ArchiveBlob(bool Original, Sha256Digest Digest)
{
    public ArchiveBlob(DocumentAssetKind kind, string sha256)
        : this(kind == DocumentAssetKind.Original, Sha256Digest.Parse(sha256))
    {
    }

    /// <summary>A kind in the same namespace.</summary>
    public DocumentAssetKind Kind => Original ? DocumentAssetKind.Original : DocumentAssetKind.ArchivePdf;

    public string PathWith(string extension) => (Original ? ArchiveFormat.Originals : ArchiveFormat.Derivatives) + Digest + extension;
}
