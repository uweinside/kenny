namespace Kenny.Core.Configuration;

public sealed class OcrOptions
{
    public OcrEngine Engine { get; set; } = OcrEngine.Tesseract;

    /// <summary>Prototype mode: the owner declares that only test documents are scanned (decision 18).</summary>
    public bool TestDocumentsOnly { get; set; }

    /// <summary>Set only once Mistral has confirmed Zero Data Retention for the OCR endpoint.</summary>
    public bool MistralRetentionConfirmed { get; set; }
}
