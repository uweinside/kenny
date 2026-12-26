namespace Kenny.Core.Ai;

/// <summary>Vectors in input order, or an expected failure with no vectors.</summary>
public sealed record EmbeddingResult(IReadOnlyList<ReadOnlyMemory<float>> Vectors, EmbeddingFailure? Failure = null);
