using System.Globalization;
using System.Xml.Linq;
using Kenny.Core.Configuration;

namespace Kenny.Core.Escl;

public enum InputSource
{
    Platen,
    Feeder,
}

/// <summary>What to scan: source, duplex, colour, resolution and format. The region is always A4.</summary>
public sealed record ScanRequest(InputSource Source, bool Duplex, ColorMode Color, int Resolution, string Format = "image/jpeg")
{
    /// <summary>A4 in eSCL's unit, 1/300 inch: 210 × 297 mm.</summary>
    public const int A4Width = 2480;
    public const int A4Height = 3508;

    public static ScanRequest For(PresetOptions preset, string format = "image/jpeg")
    {
        ArgumentNullException.ThrowIfNull(preset);
        return preset.Mode switch
        {
            ScanMode.PageByPage => new ScanRequest(InputSource.Platen, false, preset.Color, preset.Resolution, format),
            ScanMode.Simplex => new ScanRequest(InputSource.Feeder, false, preset.Color, preset.Resolution, format),
            ScanMode.Duplex => new ScanRequest(InputSource.Feeder, true, preset.Color, preset.Resolution, format),
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset.Mode, "Unknown scan mode."),
        };
    }

    /// <summary>The <c>ScanSettings</c> document for <c>POST /eSCL/ScanJobs</c>.</summary>
    public string ToXml()
    {
        XNamespace scan = EsclNames.Scan;
        XNamespace pwg = EsclNames.Pwg;
        static string N(int value) => value.ToString(CultureInfo.InvariantCulture);
        var settings = new XElement(scan + "ScanSettings",
            new XAttribute(XNamespace.Xmlns + "scan", scan),
            new XAttribute(XNamespace.Xmlns + "pwg", pwg),
            new XElement(pwg + "Version", "2.63"),
            new XElement(scan + "Intent", "Document"),
            new XElement(pwg + "ScanRegions", new XAttribute(pwg + "MustHonor", "false"),
                new XElement(pwg + "ScanRegion",
                    new XElement(pwg + "ContentRegionUnits", "escl:ThreeHundredthsOfInches"),
                    new XElement(pwg + "XOffset", 0),
                    new XElement(pwg + "YOffset", 0),
                    new XElement(pwg + "Width", N(A4Width)),
                    new XElement(pwg + "Height", N(A4Height)))),
            new XElement(pwg + "InputSource", Source == InputSource.Platen ? "Platen" : "Feeder"),
            new XElement(scan + "ColorMode", Color.ToString()),
            new XElement(scan + "XResolution", N(Resolution)),
            new XElement(scan + "YResolution", N(Resolution)),
            new XElement(pwg + "DocumentFormat", Format),
            new XElement(scan + "DocumentFormatExt", Format));
        if (Source == InputSource.Feeder)
            settings.Add(new XElement(scan + "Duplex", Duplex ? "true" : "false"));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), settings).ToString(SaveOptions.DisableFormatting);
    }
}
