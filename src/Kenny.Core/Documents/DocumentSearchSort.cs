namespace Kenny.Core.Documents;

/// <summary>Archive result ordering. Missing dates sort last, with document ID breaking ties.</summary>
public enum DocumentSearchSort
{
    Relevance,
    Newest,
    Oldest,
    Title,
}
