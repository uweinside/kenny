namespace Kenny.Core.Settings;

/// <summary>One section of the settings changed in the UI, as JSON, with who changed it last and when.</summary>
public sealed class SettingRow
{
    public required string Key { get; init; }
    public required string Json { get; set; }
    public required string ChangedBy { get; set; }
    public DateTimeOffset Changed { get; set; }
}
