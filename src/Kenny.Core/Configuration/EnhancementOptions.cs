namespace Kenny.Core.Configuration;

/// <summary>Settings of the page enhancement (docs/design.md, "Enhancement").</summary>
public sealed class EnhancementOptions
{
    /// <summary>A page whose share of dark pixels stays below this is blank. A typed letter page has about 4 %.</summary>
    public double BlankDarkShare { get; set; } = 0.005;
}
