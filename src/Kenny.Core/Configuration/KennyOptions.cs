namespace Kenny.Core.Configuration;

/// <summary>All settings of kenny, bound from the configuration section <c>Kenny</c>. See docs/design.md, "Configuration".</summary>
public sealed class KennyOptions
{
    public const string Section = "Kenny";

    public PaperlessOptions Paperless { get; set; } = new();
    public MistralOptions Mistral { get; set; } = new();
    public OcrOptions Ocr { get; set; } = new();
    public EnhancementOptions Enhancement { get; set; } = new();
    public ContextOptions Context { get; set; } = new();
    public IList<ScannerOptions> Scanners { get; init; } = [];
    public IList<PresetOptions> Presets { get; init; } = [];
    public JobsOptions Jobs { get; set; } = new();
    public ArchiveOptions Archive { get; set; } = new();
    public TransferOptions Transfer { get; set; } = new();
    public SignInOptions SignIn { get; set; } = new();
    public DisplayOptions Display { get; set; } = new();
    public DatabaseOptions Database { get; set; } = new();
}
