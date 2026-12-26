namespace Kenny.Core.Ai;

/// <summary>Whether a failed embedding call affects all inputs or only those submitted.</summary>
public enum EmbeddingFailure
{
    Unavailable,
    Rejected,
}
