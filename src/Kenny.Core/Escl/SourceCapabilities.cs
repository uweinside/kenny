using Kenny.Core.Configuration;

namespace Kenny.Core.Escl;

/// <summary>What one input source (glass, feeder simplex, feeder duplex) can do.</summary>
public sealed record SourceCapabilities(
    IReadOnlyList<ColorMode> ColorModes,
    IReadOnlyList<int> Resolutions,
    IReadOnlyList<string> DocumentFormats);
