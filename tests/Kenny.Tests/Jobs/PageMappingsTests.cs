using Kenny.Core.Imaging;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;

namespace Kenny.Tests.Jobs;

public sealed class PageMappingsTests
{
    [Fact]
    public void Omitted_blank_pages_keep_original_and_ocr_page_numbers()
    {
        EnhancedPage[] pages =
        [
            new(1, 0, false, 0.02, false),
            new(2, 0, false, 0.0001, true),
            new(3, 0, false, 0.03, false),
        ];
        var identified = PageMappings.Identify(pages, ["page-001.jpg", "page-002.jpg", "page-003.png"]);

        Assert.Collection(
            identified,
            page => Assert.Equal((1, "page-001.jpg", "enhanced/page-001.jpg", 1), Identity(page)),
            page => Assert.Equal((2, "page-002.jpg", "enhanced/page-002.jpg", null), Identity(page)),
            page => Assert.Equal((3, "page-003.png", "enhanced/page-003.jpg", 2), Identity(page)));

        var tesseract = PageMappings.Tesseract("First source page\fThird source page\f", identified);
        var mistral = PageMappings.Mistral(
            [new OcrPageText(1, "First engine page"), new OcrPageText(2, "Third engine page")],
            identified);

        Assert.Equal([(1, 1), (2, 3)], tesseract.Select(page => (page.Number, page.SourcePage)));
        Assert.Equal([(1, 1), (2, 3)], mistral.Select(page => (page.Number, page.SourcePage)));
        Assert.Equal(["First source page", "Third source page"], tesseract.Select(page => page.Text));
    }

    static (int, string, string, int?) Identity(EnhancedPage page) =>
        (page.Number, page.OriginalFile, page.PreviewFile, page.OcrPage);
}
