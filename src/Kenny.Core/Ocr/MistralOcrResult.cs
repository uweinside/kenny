namespace Kenny.Core.Ocr;

/// <summary>Mistral OCR's text and the pages it charged, or why there is no text.</summary>
public sealed record MistralOcrResult(
    string? Text,
    int Pages,
    MistralOcrProblem? Problem,
    int StatusCode,
    IReadOnlyList<OcrPageText>? PageTexts = null);
