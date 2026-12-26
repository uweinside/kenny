using Kenny.Core.Documents;

namespace Kenny.Core.Maintenance;

/// <summary>An accepted D8 correction that may support a future metadata proposal.</summary>
public sealed record CorrectionExample(
    Guid CorrectionId,
    Guid DocumentId,
    int Revision,
    DateTimeOffset ReviewedAt,
    DocumentMetadataSnapshot Before,
    DocumentMetadataSnapshot After);
