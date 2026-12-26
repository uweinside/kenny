namespace Kenny.Core.Configuration;

public sealed class ContextOptions
{
    /// <summary>Domain context in OmNom's format, imported once and exported after changes. The real file stays outside Git.</summary>
    public string File { get; set; } = "/config/context.json";
}
