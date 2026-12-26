using Kenny.Core.Configuration;

namespace Kenny.Core.Escl;

/// <summary>Checks a preset against a scanner's capabilities (docs/design.md, "Presets").</summary>
public static class PresetAvailability
{
    /// <summary>Formats kenny can process: JPEG pages preferred, PDF rasterised as a fallback.</summary>
    public static readonly IReadOnlyList<string> UsableFormats = ["image/jpeg", "application/pdf"];

    /// <summary>Returns null when the preset can run, otherwise the first problem found.</summary>
    public static PresetProblem? Check(PresetOptions preset, ScannerCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(capabilities);

        var source = preset.Mode switch
        {
            ScanMode.PageByPage => capabilities.Platen,
            ScanMode.Simplex => capabilities.AdfSimplex,
            ScanMode.Duplex => capabilities.AdfDuplex,
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset.Mode, "Unknown scan mode."),
        };
        if (source is null)
            return preset.Mode switch
            {
                ScanMode.PageByPage => PresetProblem.NoGlass,
                ScanMode.Simplex => PresetProblem.NoFeeder,
                ScanMode.Duplex => PresetProblem.NoDuplexFeeder,
                _ => throw new ArgumentOutOfRangeException(nameof(preset), preset.Mode, "Unknown scan mode."),
            };
        if (!source.Resolutions.Contains(preset.Resolution))
            return PresetProblem.ResolutionNotSupported;
        if (!source.ColorModes.Contains(preset.Color))
            return PresetProblem.ColorModeNotSupported;
        if (!source.DocumentFormats.Any(f => UsableFormats.Contains(f, StringComparer.OrdinalIgnoreCase)))
            return PresetProblem.NoUsableFormat;
        return null;
    }
}
