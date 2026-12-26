namespace Kenny.Core.Documents;

/// <summary>A visible archive hit and, for a text search, its best matching passage.</summary>
public sealed record DocumentSearchHit(Guid DocumentId, string Title, DateOnly? DocumentDate, DocumentSearchHit.Passage? Match)
{
    /// <summary>A page citation, or a title/summary match when no page is set.</summary>
    public sealed record Passage(Guid? PageId, int? PageNumber, IReadOnlyList<Span> Spans);

    /// <summary>Plain text, never HTML. Render this as text even when highlighted.</summary>
    public sealed record Span(string Text, bool Highlighted);
}
