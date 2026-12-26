namespace Kenny.Core.Research;

/// <summary>The visible identity and optimistic revision of one persisted Research selection item.</summary>
public sealed record ResearchSelectedDocument(Guid Id, string Title, int Revision, bool Owned);
