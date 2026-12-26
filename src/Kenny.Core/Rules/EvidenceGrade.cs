namespace Kenny.Core.Rules;

/// <summary>How well a quotation from the model is found in the OCR text.</summary>
public enum EvidenceGrade
{
    /// <summary>Found word for word, apart from whitespace and case.</summary>
    Verbatim,

    /// <summary>Found after removing punctuation and accents.</summary>
    Normalised,

    /// <summary>A quotation with "..." whose pieces appear in order, close together.</summary>
    Fragments,

    /// <summary>Not found.</summary>
    Open,
}
