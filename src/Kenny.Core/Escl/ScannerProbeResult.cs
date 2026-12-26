using Kenny.Core.Configuration;

namespace Kenny.Core.Escl;

/// <summary>The result of checking one scanner: its capabilities and state, and which presets it can run.</summary>
public sealed record ScannerProbeResult(
    ScannerOptions Scanner,
    ProbeFailure? Failure,
    ScannerCapabilities? Capabilities,
    ScannerStatus? Status,
    IReadOnlyList<PresetCheck> Presets);

/// <summary>A preset and the reason it cannot run on the scanner, or null when it can.</summary>
public sealed record PresetCheck(PresetOptions Preset, PresetProblem? Problem);
