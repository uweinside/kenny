namespace Kenny.Core.Maintenance;

/// <summary>The input for one explicit metadata correction rule.</summary>
public sealed record CorrectionRuleDraft(
    CorrectionRuleTarget Target,
    string? TargetName,
    string Match,
    string Replacement,
    string? Reason = null,
    bool HouseholdVisible = false);
