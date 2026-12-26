using ImageMagick;
using Kenny.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Imaging;

/// <summary>
/// Enhances one scanned page (docs/design.md, "Enhancement"): deskew, detect blank pages, stretch the contrast.
/// Colour stays colour; orientation is left to <c>ocrmypdf --rotate-pages</c>. There is no automatic crop: on a white lid
/// the paper's edge cannot be told from the lid, so a crop would cut a short letter down to its text.
/// </summary>
public sealed class PageEnhancer(IOptions<KennyOptions> options)
{
    const double MinSkew = 0.3;
    const double MaxSkew = 10;

    /// <summary>Reads <paramref name="source"/>, writes the enhanced JPEG to <paramref name="target"/> and reports what it did.</summary>
    public EnhancedPage Enhance(string source, string target, int number)
    {
        using var image = new MagickImage(source);
        var density = image.Density.X > 0 ? image.Density.X : 300;
        var (width, height) = (image.Width, image.Height);

        var angle = SkewAngle(image);
        var deskew = Math.Abs(angle) is >= MinSkew and <= MaxSkew;
        if (deskew)
        {
            image.BackgroundColor = MagickColors.White;
            image.Deskew(new Percentage(40));
            // Deskewing enlarges the canvas; cut it back to the scanned size around the centre.
            image.Crop(new MagickGeometry(width, height) { X = 0, Y = 0 }, Gravity.Center);
            image.ResetPage();
        }

        var darkShare = DarkShare(image);
        image.ContrastStretch(new Percentage(0.5), new Percentage(0.5));

        image.Density = new Density(density, density, DensityUnit.PixelsPerInch);
        image.Format = MagickFormat.Jpeg;
        image.Quality = 85;
        image.Write(target);
        return new EnhancedPage(number, Math.Round(angle, 2), deskew, Math.Round(darkShare, 5), darkShare < options.Value.Enhancement.BlankDarkShare);
    }

    // Deskew on a copy tells the angle without changing the page.
    static double SkewAngle(MagickImage image)
    {
        using var probe = (MagickImage)image.Clone();
        probe.ColorType = ColorType.Grayscale;
        return probe.Deskew(new Percentage(40));
    }

    // Share of dark pixels, without a border of 2 % where scanner shadows sit.
    static double DarkShare(MagickImage image)
    {
        using var probe = (MagickImage)image.Clone();
        probe.Shave((uint)(image.Width * 0.02), (uint)(image.Height * 0.02));
        probe.ColorType = ColorType.Grayscale;
        probe.Threshold(new Percentage(50));
        var mean = probe.Statistics().Composite().Mean;
        return 1 - mean / Quantum.Max;
    }
}
