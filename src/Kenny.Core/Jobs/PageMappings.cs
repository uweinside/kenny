using Kenny.Core.Imaging;
using Kenny.Core.Ocr;

namespace Kenny.Core.Jobs;

internal static class PageMappings
{
    public static IReadOnlyList<EnhancedPage> Identify(
        IReadOnlyList<EnhancedPage> pages,
        IReadOnlyList<string> sourceFiles)
    {
        if (pages.Count != sourceFiles.Count)
            throw new InvalidOperationException("The enhancement and source page counts differ.");
        if (pages.Count > 0 && pages.All(p => p.OriginalFile.Length > 0 && p.PreviewFile.Length > 0))
            return pages;

        var ocrPage = 0;
        var identified = new List<EnhancedPage>(pages.Count);
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            identified.Add(page with
            {
                OriginalFile = Path.GetFileName(sourceFiles[index]),
                PreviewFile = JobFolders.EnhancedPage(page.Number),
                OcrPage = page.Blank ? null : ++ocrPage,
            });
        }
        return identified;
    }

    public static IReadOnlyList<OcrPage> Tesseract(string sidecar, IReadOnlyList<EnhancedPage> pages)
    {
        var expected = pages.Count(p => !p.Blank);
        var chunks = sidecar.Split('\f').ToList();
        while (chunks.Count > expected && string.IsNullOrWhiteSpace(chunks[^1]))
            chunks.RemoveAt(chunks.Count - 1);
        if (chunks.Count > expected)
            throw new InvalidOperationException("Tesseract returned more page separators than source pages.");
        while (chunks.Count < expected)
            chunks.Add("");
        return Link(chunks.Select((text, index) => new OcrPageText(index + 1, text.Trim())), pages);
    }

    public static IReadOnlyList<OcrPage> Mistral(
        IEnumerable<OcrPageText> enginePages,
        IReadOnlyList<EnhancedPage> pages) =>
        Link(enginePages, pages);

    static List<OcrPage> Link(IEnumerable<OcrPageText> enginePages, IReadOnlyList<EnhancedPage> pages)
    {
        var byOcrPage = pages.Where(p => p.OcrPage is not null).ToDictionary(p => p.OcrPage.GetValueOrDefault());
        return enginePages
            .OrderBy(p => p.Number)
            .Select(p =>
            {
                if (!byOcrPage.TryGetValue(p.Number, out var source))
                    throw new InvalidOperationException($"OCR page {p.Number} has no source page.");
                return new OcrPage(p.Number, source.Number, p.Text);
            })
            .ToList();
    }
}
