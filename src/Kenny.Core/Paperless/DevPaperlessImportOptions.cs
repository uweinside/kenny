namespace Kenny.Core.Paperless;

/// <summary>Local directory containing a complete, unsplit development Paperless export.</summary>
public sealed class DevPaperlessImportOptions
{
    public const string Section = "Kenny:DevSupport";
    public string PaperlessExportFolder { get; set; } = "~/.config/kenny/paperless-export";
}
