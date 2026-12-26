namespace Kenny.Core.Maintenance;

/// <summary>The deterministic archive problem represented by a maintenance suggestion.</summary>
public enum MaintenanceSuggestionKind
{
    DuplicateOriginal,
    InconsistentCorrespondent,
    MissingTypedField,
    PoorOcr,
}
