using Kenny.Core.Escl;

namespace Kenny.Core.Configuration;

public sealed class ScannerOptions
{
    public string Name { get; set; } = "";

    /// <summary>Base address of the scanner, such as <c>http://192.168.178.20</c>. <see cref="EsclRoot"/> is appended.</summary>
    public string Url { get; set; } = "";

    public string EsclRoot { get; set; } = "/eSCL";

    /// <summary>The capabilities discovered on the last successful setup probe, if any.</summary>
    public ScannerCapabilities? Capabilities { get; set; }
}
