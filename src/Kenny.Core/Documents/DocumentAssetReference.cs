namespace Kenny.Core.Documents;

/// <summary>The information needed to serve one authorized archive asset.</summary>
public sealed record DocumentAssetReference(Guid Id, DocumentAssetKind Kind, string Sha256, string MediaType);
