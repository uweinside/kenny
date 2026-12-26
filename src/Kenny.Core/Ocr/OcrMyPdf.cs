using ImageMagick;

namespace Kenny.Core.Ocr;

/// <summary>
/// Builds the PDF that goes to Paperless: the enhanced pages as a PDF, then <c>ocrmypdf</c> with Tesseract for a text layer
/// (docs/design.md, "OCR"). The sidecar file holds Tesseract's text.
/// </summary>
public sealed class OcrMyPdf(ExternalTool tool)
{
    public const string Tool = "ocrmypdf";

    /// <summary>Generous for a few pages on the NAS; a stuck run must not block the queue for ever.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <summary>Writes the images as one PDF, one page each, at the images' resolution.</summary>
    public static void BuildImagePdf(IReadOnlyList<string> images, string pdf)
    {
        ArgumentNullException.ThrowIfNull(images);
        using var pages = new MagickImageCollection();
        foreach (var file in images)
        {
            var page = new MagickImage(file);
            page.Settings.Compression = CompressionMethod.JPEG;
            page.Quality = 85;
            pages.Add(page);
        }
        pages.Write(pdf, MagickFormat.Pdf);
    }

    /// <summary>Runs <c>ocrmypdf</c> on <paramref name="input"/>. Throws <see cref="ToolMissingException"/> when it is not installed.</summary>
    public Task<ToolResult> RunAsync(string input, string output, string sidecar, CancellationToken cancellationToken)
    {
        string[] arguments =
        [
            "-l", "deu+eng",
            "--rotate-pages",
            "--output-type", "pdfa",
            "--optimize", "1",
            "--sidecar", sidecar,
            input,
            output,
        ];
        return tool.RunAsync(Tool, arguments, Path.GetDirectoryName(output) ?? ".", Timeout, cancellationToken);
    }
}
