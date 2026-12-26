namespace Kenny.Core.Ocr;

/// <summary>Why Mistral OCR gave no text, so Tesseract's text was used. The UI turns these into messages.</summary>
public enum MistralOcrProblem
{
    /// <summary>The key file is missing or empty.</summary>
    NoKey,

    /// <summary>401 or 403: the key is wrong or lacks access.</summary>
    Unauthorized,

    /// <summary>402: the Mistral account has no credit.</summary>
    PaymentRequired,

    /// <summary>429 after the retries.</summary>
    RateLimited,

    /// <summary>5xx after the retries.</summary>
    ServerError,

    /// <summary>No connection or no answer in time, after the retries.</summary>
    Unreachable,

    /// <summary>Another HTTP status, or an answer kenny cannot read.</summary>
    InvalidResponse,

    /// <summary>Mistral answered without any text.</summary>
    EmptyText,

    /// <summary>The daily limit for paid requests is reached (decisions 16 and 20).</summary>
    DailyLimit,
}
