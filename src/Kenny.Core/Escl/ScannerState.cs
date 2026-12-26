namespace Kenny.Core.Escl;

/// <summary>The PWG scanner state from <c>ScannerStatus</c>.</summary>
public enum ScannerState
{
    Unknown,
    Idle,
    Processing,
    Testing,
    Stopped,
    Down,
}
