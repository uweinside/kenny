namespace Kenny.Core.Ocr;

/// <summary>Text from one OCR engine page, linked back to the ordered source page.</summary>
public sealed record OcrPage(int Number, int SourcePage, string Text);
