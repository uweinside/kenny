namespace Kenny.Core.Tags;

/// <summary>A visible document that a person may open to understand a tag disagreement.</summary>
public sealed record TagTrackDisagreement(Guid DocumentId, string Title, DateTimeOffset ReviewedAt, TagTrackOutcome Outcome);
