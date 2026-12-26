namespace Kenny.Core.Documents;

/// <summary>An inclusive numeric field range. Money requires an exact currency; bounds may be open.</summary>
public sealed record DocumentNumericRange(int FieldId, decimal? Minimum, decimal? Maximum, string? Currency = null);
