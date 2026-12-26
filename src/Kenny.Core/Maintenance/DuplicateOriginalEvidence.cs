namespace Kenny.Core.Maintenance;

/// <summary>Evidence for documents that refer to the same original bytes.</summary>
public sealed record DuplicateOriginalEvidence(string Sha256) : MaintenanceEvidence;
