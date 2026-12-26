namespace Kenny.Core.Ai;

/// <summary>Why there is no metadata proposal. The job still reaches the review, with empty fields. The UI turns these into messages.</summary>
public enum AnalysisProblem
{
    /// <summary>The OCR found no text to analyse.</summary>
    NoText,

    /// <summary><c>context.json</c> is missing or invalid.</summary>
    NoContext,

    NoKey,

    /// <summary>401 or 403.</summary>
    Unauthorized,

    /// <summary>402: no credit.</summary>
    PaymentRequired,

    /// <summary>404: the model does not exist.</summary>
    ModelNotFound,

    /// <summary>429 after the retries: try again later.</summary>
    RateLimited,

    /// <summary>408 or 5xx after the retries.</summary>
    ServerError,

    /// <summary>Another HTTP status that is not retried.</summary>
    Refused,

    /// <summary>No connection or no answer in time, after the retries.</summary>
    Unreachable,

    /// <summary>The reply broke the JSON schema in every attempt.</summary>
    InvalidReply,

    /// <summary>The reply was cut off even with the larger token limit.</summary>
    TokenLimit,

    /// <summary>The daily limit for paid requests is reached.</summary>
    DailyLimit,
}
