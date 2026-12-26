namespace Kenny.Core.Configuration;

/// <summary>How the UI shows dates and times (docs/design.md, "Configuration"). .NET custom format strings.</summary>
public sealed class DisplayOptions
{
    /// <summary>A date, such as 26.12.2026. Must show day, month and year, so it can be read back unambiguously.</summary>
    public string DateFormat { get; set; } = "dd.MM.yyyy";

    /// <summary>A time of day, shown after the date where both are shown.</summary>
    public string TimeFormat { get; set; } = "HH:mm";
}
