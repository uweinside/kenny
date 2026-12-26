using Kenny.Core.Documents;

namespace Kenny.RecoveryRehearsal;

/// <summary>Identifiers and hashes that define one synthetic recovery fixture.</summary>
public sealed record RecoveryManifest(
    int OwnerId,
    string OwnerName,
    string SecurityStamp,
    string ReviewJobId,
    string DoneJobId,
    Guid DocumentId,
    string SearchText,
    IReadOnlyList<RecoveryManifest.FileHash> Files,
    IReadOnlyList<RecoveryManifest.AssetHash> Assets)
{
    /// <summary>A repository-relative file and its lowercase SHA-256.</summary>
    public sealed record FileHash(string Path, string Sha256);

    /// <summary>An archive asset kind and the SHA-256 stored in the document row.</summary>
    public sealed record AssetHash(DocumentAssetKind Kind, string Sha256);
}
