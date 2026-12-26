namespace Kenny.Core.Research;

/// <summary>A verified document/page quotation supporting one answer claim.</summary>
public sealed record ResearchCitation(Guid DocumentId, Guid PageId, int PageNumber, string Quote);
