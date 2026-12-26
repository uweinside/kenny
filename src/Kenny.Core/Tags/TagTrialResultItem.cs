namespace Kenny.Core.Tags;

/// <summary>One non-mutating trial answer, with the model's short reason and its OCR passage.</summary>
public sealed record TagTrialResultItem(
    Guid DocumentId,
    string Title,
    bool HasTag,
    TagTrialOutcome Outcome,
    string Reason,
    string Quote);
