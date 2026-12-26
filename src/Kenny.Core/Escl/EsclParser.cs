using System.Globalization;
using System.Xml.Linq;
using Kenny.Core.Configuration;

namespace Kenny.Core.Escl;

/// <summary>Reads eSCL XML documents. Unknown elements and values are ignored, so devices with extensions still work.</summary>
public static class EsclParser
{
    static readonly XNamespace Scan = EsclNames.Scan;
    static readonly XNamespace Pwg = EsclNames.Pwg;

    public static ScannerCapabilities ParseCapabilities(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new FormatException("ScannerCapabilities document is empty.");
        if (root.Name != Scan + "ScannerCapabilities")
            throw new FormatException("The response is not a ScannerCapabilities document.");
        var model = (string?)root.Element(Pwg + "MakeAndModel") ?? "";

        var platen = Source(root.Element(Scan + "Platen")?.Element(Scan + "PlatenInputCaps"));
        var adf = root.Element(Scan + "Adf");
        var simplex = Source(adf?.Element(Scan + "AdfSimplexInputCaps"));
        var duplex = Source(adf?.Element(Scan + "AdfDuplexInputCaps"));

        // Some devices announce duplex only as an ADF option and reuse the simplex capabilities.
        var duplexOption = adf?.Element(Scan + "AdfOptions")?.Elements(Scan + "AdfOption")
            .Any(o => string.Equals(o.Value.Trim(), "Duplex", StringComparison.OrdinalIgnoreCase)) ?? false;
        if (duplex is null && duplexOption)
            duplex = simplex;

        return new ScannerCapabilities(model.Trim(), platen, simplex, duplex);
    }

    public static ScannerStatus ParseStatus(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new FormatException("ScannerStatus document is empty.");
        if (root.Name != Scan + "ScannerStatus")
            throw new FormatException("The response is not a ScannerStatus document.");
        var state = ((string?)root.Element(Pwg + "State"))?.Trim() switch
        {
            "Idle" => ScannerState.Idle,
            "Processing" => ScannerState.Processing,
            "Testing" => ScannerState.Testing,
            "Stopped" => ScannerState.Stopped,
            "Down" => ScannerState.Down,
            _ => ScannerState.Unknown,
        };
        var adf = ((string?)root.Element(Scan + "AdfState"))?.Trim() switch
        {
            null or "" => AdfState.None,
            "ScannerAdfLoaded" => AdfState.Loaded,
            "ScannerAdfEmpty" => AdfState.Empty,
            "ScannerAdfJam" => AdfState.Jam,
            "ScannerAdfDoorOpen" or "ScannerAdfHatchOpen" => AdfState.DoorOpen,
            _ => AdfState.Other,
        };
        return new ScannerStatus(state, adf);
    }

    static SourceCapabilities? Source(XElement? caps)
    {
        if (caps is null)
            return null;
        var profiles = caps.Descendants(Scan + "SettingProfile").ToList();

        var colorModes = profiles.Descendants(Scan + "ColorMode")
            .Select(e => Enum.TryParse<ColorMode>(e.Value.Trim(), out var mode) ? mode : (ColorMode?)null)
            .OfType<ColorMode>().Distinct().ToList();

        var resolutions = profiles.Descendants(Scan + "DiscreteResolution")
            .Select(e => (string?)e.Element(Scan + "XResolution"))
            .Select(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi) ? dpi : 0)
            .Where(dpi => dpi > 0).Distinct().Order().ToList();

        var formats = profiles.Descendants()
            .Where(e => e.Name == Pwg + "DocumentFormat" || e.Name == Scan + "DocumentFormatExt")
            .Select(e => e.Value.Trim()).Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return new SourceCapabilities(colorModes, resolutions, formats);
    }
}
