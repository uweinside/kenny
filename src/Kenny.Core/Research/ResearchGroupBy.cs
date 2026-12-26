namespace Kenny.Core.Research;

/// <summary>How visible search results are presented in a research workspace.</summary>
public enum ResearchGroupBy
{
    None,
    /// <summary>Retained for older workspaces; restored as no grouping.</summary>
    Correspondent,
    Type,
    Month,
}
