namespace Kenny.Core.Ai;

/// <summary>Why one chat request gave no answer text.</summary>
public enum ChatFailure
{
    NoKey,

    /// <summary>An HTTP error; the status code says which.</summary>
    Http,

    /// <summary>No connection or no answer within the timeout.</summary>
    Unreachable,

    /// <summary>An answer without any text (only reasoning, or empty).</summary>
    NoText,

    /// <summary>An answer kenny cannot read.</summary>
    InvalidResponse,
}
