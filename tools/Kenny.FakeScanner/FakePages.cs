using ImageMagick;
using ImageMagick.Drawing;

namespace Kenny.FakeScanner;

/// <summary>Draws synthetic A4 pages with a little German text, so OCR has something to read.</summary>
public static class FakePages
{
    static readonly string[] Lines =
    [
        "Synthetisches Testdokument",
        "Musterfirma GmbH, Beispielstraße 1, 12345 Beispielstadt",
        "Rechnung Nr. 2024-118 vom 01.03.2024",
        "Gesamtbetrag: 123,45 EUR",
    ];

    public static byte[] Jpeg(int page, int resolution, string colorMode)
    {
        // The A4 region kenny asks for, in pixels: 2480 × 3508 at 300 dpi, as the HP delivers it.
        var width = (uint)(2480 * resolution / 300);
        var height = (uint)(3508 * resolution / 300);
        using var image = new MagickImage(MagickColors.White, width, height);
        image.Density = new Density(resolution, resolution, DensityUnit.PixelsPerInch);

        var size = resolution / 300.0;
        var drawables = new Drawables()
            .FillColor(MagickColors.Black)
            .FontPointSize(36 * size * 300 / 72)
            .Text(200 * size, 400 * size, $"Fake scanner – Seite {page}")
            .FontPointSize(14 * size * 300 / 72);
        for (var i = 0; i < Lines.Length; i++)
            drawables.Text(200 * size, (600 + 90 * i) * size, Lines[i]);
        // A coloured box, so colour scans are visibly in colour.
        drawables.FillColor(new MagickColor("#2563eb")).Rectangle(200 * size, 1100 * size, 900 * size, 1300 * size);
        drawables.Draw(image);

        if (colorMode == "Grayscale8")
            image.ColorType = ColorType.Grayscale;
        else if (colorMode == "BlackAndWhite1")
            image.ColorType = ColorType.Bilevel;

        image.Format = MagickFormat.Jpeg;
        image.Quality = 85;
        return image.ToByteArray();
    }
}
