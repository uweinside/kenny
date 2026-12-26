namespace Kenny.Core.Paperless;

/// <summary>Why a Paperless request did not succeed. The UI turns these into messages.</summary>
public enum PaperlessProblem
{
    /// <summary>The token file is missing or empty.</summary>
    NoToken,

    /// <summary>401: the token is wrong.</summary>
    Unauthorized,

    /// <summary>403: the user <c>kenny</c> lacks a permission.</summary>
    Forbidden,

    NotFound,

    /// <summary>Another 4xx: Paperless refused the request.</summary>
    Rejected,

    ServerError,

    /// <summary>No answer: connection refused, name not found or timeout.</summary>
    Unreachable,

    /// <summary>An answer kenny cannot read.</summary>
    InvalidResponse,

    /// <summary>The visible inventory is missing IDs reported by the source or independent export.</summary>
    IncompleteInventory,

    /// <summary>Source reads disagree with one another or with the independent export.</summary>
    InconsistentSource,
}
