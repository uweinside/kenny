namespace Kenny.Core.Maintenance;

/// <summary>An explicit, structured rule stored separately from accepted document corrections.</summary>
public sealed class CorrectionRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required int OwnerId { get; init; }
    public bool HouseholdVisible { get; init; }
    public CorrectionRuleTarget Target { get; init; }
    public string TargetName { get; init; } = "";
    public required string Match { get; init; }
    public required string Replacement { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
