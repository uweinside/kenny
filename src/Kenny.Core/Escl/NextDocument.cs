namespace Kenny.Core.Escl;

public enum NextDocumentKind
{
    /// <summary>200: one page.</summary>
    Page,
    /// <summary>404: no more pages, the job is finished.</summary>
    Done,
    /// <summary>503: not ready yet, ask again.</summary>
    NotReady,
    /// <summary>410: the job was aborted or cancelled.</summary>
    Gone,
    /// <summary>Any other HTTP status.</summary>
    Failed,
}

/// <summary>The answer to <c>GET …/NextDocument</c>.</summary>
public sealed record NextDocument(NextDocumentKind Kind, byte[]? Data, string? ContentType, int StatusCode);
