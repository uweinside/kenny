namespace Kenny.Core.Configuration;

public enum OcrEngine
{
    /// <summary>Local OCR only.</summary>
    Tesseract,

    /// <summary>Mistral OCR for the text the AI reads; needs confirmed retention.</summary>
    Mistral,

    /// <summary>Prototype: both engines on every job, the AI reads the Mistral text (decision 18).</summary>
    Compare,
}
