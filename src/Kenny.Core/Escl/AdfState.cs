namespace Kenny.Core.Escl;

/// <summary>The feeder state from <c>ScannerStatus</c>, where the scanner reports one.</summary>
public enum AdfState
{
    None,
    Loaded,
    Empty,
    Jam,
    DoorOpen,
    Other,
}
