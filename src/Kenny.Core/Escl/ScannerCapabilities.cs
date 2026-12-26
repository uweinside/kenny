namespace Kenny.Core.Escl;

/// <summary>A scanner's capabilities from <c>GET /eSCL/ScannerCapabilities</c>. A missing source is null.</summary>
public sealed record ScannerCapabilities(
    string MakeAndModel,
    SourceCapabilities? Platen,
    SourceCapabilities? AdfSimplex,
    SourceCapabilities? AdfDuplex);
