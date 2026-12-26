namespace Kenny.Core.Ocr;

/// <summary>A page returned by an OCR engine, before it is linked to a source page.</summary>
public sealed record OcrPageText(int Number, string Text);
