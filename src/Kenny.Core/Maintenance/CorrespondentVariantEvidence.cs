namespace Kenny.Core.Maintenance;

/// <summary>One spelling of a correspondent in an inconsistent-name group.</summary>
public sealed record CorrespondentVariantEvidence(int CorrespondentId, string Name, int DocumentCount) : MaintenanceEvidence;
