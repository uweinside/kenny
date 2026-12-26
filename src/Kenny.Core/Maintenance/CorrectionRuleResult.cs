namespace Kenny.Core.Maintenance;

/// <summary>The outcome of explicitly saving a correction rule.</summary>
public sealed record CorrectionRuleResult(CorrectionRuleResultStatus Status, Guid? RuleId = null);
