namespace Kenny.Core.Configuration;

public sealed class PresetOptions
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public ScanMode Mode { get; set; } = ScanMode.PageByPage;
    public int Resolution { get; set; } = 300;
    public ColorMode Color { get; set; } = ColorMode.RGB24;

    /// <summary>Paper size; only A4 for now.</summary>
    public string Size { get; set; } = "A4";

    public bool RemoveBlankPages { get; set; }
}
