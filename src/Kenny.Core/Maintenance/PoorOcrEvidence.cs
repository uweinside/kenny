using Kenny.Core.Documents;

namespace Kenny.Core.Maintenance;

/// <summary>Deterministic OCR-quality measurements for one page, excluding the page's text.</summary>
public sealed record PoorOcrEvidence(
    Guid PageId,
    PageTextEngine Engine,
    int AlphanumericCharacters,
    int Characters,
    int AlphanumericPercent) : MaintenanceEvidence;
