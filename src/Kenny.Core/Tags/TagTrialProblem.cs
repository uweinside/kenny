namespace Kenny.Core.Tags;

/// <summary>The expected reason a rule trial could not prepare or complete.</summary>
public enum TagTrialProblem
{
    InvalidDefinition,
    NoDocuments,
    Changed,
    NotAvailable,
    DailyLimit,
    Provider,
    Cancelled,
}
