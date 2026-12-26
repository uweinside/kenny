namespace Kenny.Core.Documents;

/// <summary>The producer of page text, not the OCR mode configured for a job.</summary>
public enum PageTextEngine
{
    Tesseract,
    Mistral,
    Embedded,
}
