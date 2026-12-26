namespace Kenny.Tests;

/// <summary>Finds command-line tools, so tests that need them can skip with a clear message when they are missing.</summary>
public static class Tools
{
    public static bool Has(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(folder => File.Exists(Path.Combine(folder, tool)));

    public static void SkipUnlessOcrToolsAreInstalled() =>
        Assert.SkipUnless(Has("ocrmypdf") && Has("tesseract"), "ocrmypdf and tesseract are not installed; the container smoke test covers them.");

    public static void SkipUnlessPdfToolsAreInstalled() =>
        Assert.SkipUnless(Has("pdfinfo") && Has("pdftotext") && Has("pdftoppm"), "Poppler PDF tools are not installed; the container smoke test covers them.");
}
