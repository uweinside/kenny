namespace Kenny.Core.Imaging;

/// <summary>
/// The identity and enhancement result of one ordered source page. <paramref name="Number"/> is the 1-based
/// source-page number; <see cref="OcrPage"/> is null when the page is left out of the OCR document.
/// </summary>
public sealed record EnhancedPage(int Number, double SkewAngle, bool Deskewed, double DarkShare, bool Blank)
{
    /// <summary>The original scan's relative file name in the job folder.</summary>
    public string OriginalFile { get; init; } = "";

    /// <summary>The enhanced preview's relative file name in the job folder.</summary>
    public string PreviewFile { get; init; } = "";

    /// <summary>The 1-based page number in the PDF sent to each OCR engine.</summary>
    public int? OcrPage { get; init; }
}
