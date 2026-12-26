using Bunit;
using Kenny.Web.Components.Review;

namespace Kenny.Tests.Web;

public sealed class PageViewerTests : BunitContext
{
    public PageViewerTests()
    {
        Services.AddKennyLocalization();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Fit_page_is_default_and_single_pages_have_no_navigation()
    {
        var viewer = Render<PageViewer>(p => p.Add(c => c.Pages, [new PreviewPage(1, 1, "/one")]));

        Assert.Empty(viewer.FindAll("button[aria-label='Previous page'], button[aria-label='Next page'], ol[aria-label='All pages']"));
        Assert.Contains("object-contain", viewer.Find("img").ClassName, StringComparison.Ordinal);
        viewer.Find("select[aria-label='Page fit']").Change("width");
        Assert.Contains("w-full", viewer.Find("img").ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void Multipage_documents_offer_navigation()
    {
        var viewer = Render<PageViewer>(p => p.Add(c => c.Pages,
            [new PreviewPage(1, 1, "/one"), new PreviewPage(2, 2, "/two")]));

        Assert.NotEmpty(viewer.FindAll("button[aria-label='Next page'], ol[aria-label='All pages']"));
        viewer.Find("button[aria-label='Next page']").Click();
        Assert.Contains("Page 2 of 2", viewer.Markup, StringComparison.Ordinal);
    }
}
