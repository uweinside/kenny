namespace Kenny.Core.Escl;

/// <summary>Why a preset cannot run on a scanner. The UI turns these into messages.</summary>
public enum PresetProblem
{
    NoGlass,
    NoFeeder,
    NoDuplexFeeder,
    ResolutionNotSupported,
    ColorModeNotSupported,
    NoUsableFormat,
}
