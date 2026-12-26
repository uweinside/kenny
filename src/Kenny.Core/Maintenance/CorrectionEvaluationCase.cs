using Kenny.Core.Documents;

namespace Kenny.Core.Maintenance;

/// <summary>One held-out synthetic proposal compared before and after correction support.</summary>
public sealed record CorrectionEvaluationCase(
    string Id,
    DocumentMetadataSnapshot Expected,
    DocumentMetadataSnapshot WithoutSupport,
    DocumentMetadataSnapshot WithSupport);
