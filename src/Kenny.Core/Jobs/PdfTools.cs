using System.Globalization;
using Kenny.Core.Configuration;
using Kenny.Core.Ocr;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Jobs;

/// <summary>Reads PDF metadata/text and renders page previews with Poppler, without interpreting PDF as a shell command.</summary>
public sealed class PdfTools(ExternalTool tools, IOptions<KennyOptions> options)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    public async Task<int> PageCountAsync(string pdf, CancellationToken cancellationToken)
    {
        var result = await tools.RunAsync("pdfinfo", [pdf], WorkingDirectory(pdf), Timeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidPdfException();
        var line = result.Stdout.Split('\n').FirstOrDefault(l =>
            l.StartsWith("Pages:", StringComparison.OrdinalIgnoreCase));
        if (line is null
            || !int.TryParse(line["Pages:".Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pages)
            || pages < 1)
            throw new InvalidPdfException();
        if (pages > options.Value.Jobs.PdfMaxPages)
            throw new TooManyPdfPagesException(pages);
        return pages;
    }

    public async Task<IReadOnlyList<string>> TextAsync(string pdf, int pageCount, CancellationToken cancellationToken)
    {
        var sidecar = Path.Combine(WorkingDirectory(pdf), $".tmp-{Guid.NewGuid():N}.txt");
        try
        {
            var result = await tools.RunAsync("pdftotext", ["-enc", "UTF-8", "-layout", pdf, sidecar],
                WorkingDirectory(pdf), Timeout, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                throw new InvalidPdfException();
            var text = await File.ReadAllTextAsync(sidecar, cancellationToken).ConfigureAwait(false);
            var pages = text.Split('\f').ToList();
            while (pages.Count > pageCount && string.IsNullOrWhiteSpace(pages[^1]))
                pages.RemoveAt(pages.Count - 1);
            if (pages.Count > pageCount)
                throw new InvalidPdfException();
            while (pages.Count < pageCount)
                pages.Add("");
            return [.. pages.Select(page => page.Trim())];
        }
        finally
        {
            File.Delete(sidecar);
        }
    }

    public async Task<string> RenderPageAsync(string pdf, int page, CancellationToken cancellationToken)
    {
        var output = Path.Combine(WorkingDirectory(pdf), $".tmp-{Guid.NewGuid():N}");
        var result = await tools.RunAsync(
            "pdftoppm",
            ["-f", page.ToString(CultureInfo.InvariantCulture), "-l", page.ToString(CultureInfo.InvariantCulture),
                "-singlefile", "-jpeg", "-r", "150", pdf, output],
            WorkingDirectory(pdf), Timeout, cancellationToken).ConfigureAwait(false);
        var jpeg = output + ".jpg";
        if (!result.Succeeded || !File.Exists(jpeg))
        {
            File.Delete(jpeg);
            throw new InvalidPdfException();
        }
        return jpeg;
    }

    static string WorkingDirectory(string pdf) =>
        Path.GetDirectoryName(pdf) ?? ".";
}

internal sealed class InvalidPdfException : Exception;

internal sealed class TooManyPdfPagesException(int pages) : Exception
{
    public int Pages { get; } = pages;
}
