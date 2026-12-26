namespace Kenny.Core.Maintenance;

/// <summary>The detached, access-filtered form of one explicit correction rule.</summary>
public sealed record ExplicitCorrectionRule(
    Guid Id,
    CorrectionRuleTarget Target,
    string TargetName,
    string Match,
    string Replacement,
    string? Reason);
