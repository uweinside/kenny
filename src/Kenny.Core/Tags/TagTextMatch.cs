namespace Kenny.Core.Tags;

/// <summary>The subject term found in the OCR, kept only for the current proposal.</summary>
public sealed record TagTextMatch(string Definition, string Term, string Passage);
