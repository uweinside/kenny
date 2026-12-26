using Kenny.Core.Configuration;
using Kenny.Core.Escl;

namespace Kenny.Core.Settings;

/// <summary>The result of a scanner setup or settings operation.</summary>
public sealed record ScannerSettingsResult(
    ScannerOptions? Scanner = null,
    ScannerSettingsProblem? Problem = null,
    ProbeFailure? ProbeFailure = null)
{
    public bool Succeeded => Problem is null && ProbeFailure is null;
}
