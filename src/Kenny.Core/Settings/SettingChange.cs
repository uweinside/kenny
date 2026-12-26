namespace Kenny.Core.Settings;

/// <summary>Who changed a section of the settings last, and when.</summary>
public sealed record SettingChange(string ChangedBy, DateTimeOffset Changed);
