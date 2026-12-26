namespace Kenny.Core.Escl;

/// <summary>A scanner's state from <c>GET /eSCL/ScannerStatus</c>.</summary>
public sealed record ScannerStatus(ScannerState State, AdfState Adf);
