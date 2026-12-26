namespace Kenny.Core.Maintenance;

/// <summary>Evidence that a field is consistently present in the relevant visible archive group.</summary>
public sealed record MissingFieldEvidence(
    int FieldId,
    string FieldName,
    MaintenanceFieldScope Scope,
    int ScopeId,
    string ScopeName,
    int PresentDocumentCount,
    int GroupDocumentCount) : MaintenanceEvidence;
