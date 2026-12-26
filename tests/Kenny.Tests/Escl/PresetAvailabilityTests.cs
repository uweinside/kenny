using Kenny.Core.Configuration;
using Kenny.Core.Escl;

namespace Kenny.Tests.Escl;

public sealed class PresetAvailabilityTests
{
    static readonly SourceCapabilities Colour300 = new([ColorMode.RGB24, ColorMode.Grayscale8], [150, 300, 600], ["image/jpeg", "application/pdf"]);

    static readonly PresetOptions PageByPage = new() { Id = "page-by-page", Mode = ScanMode.PageByPage };
    static readonly PresetOptions Simplex = new() { Id = "simplex", Mode = ScanMode.Simplex };
    static readonly PresetOptions Duplex = new() { Id = "duplex", Mode = ScanMode.Duplex, RemoveBlankPages = true };

    [Fact]
    public void All_default_presets_run_on_a_scanner_with_glass_and_duplex_feeder()
    {
        var caps = new ScannerCapabilities("HP", Colour300, Colour300, Colour300);

        Assert.Null(PresetAvailability.Check(PageByPage, caps));
        Assert.Null(PresetAvailability.Check(Simplex, caps));
        Assert.Null(PresetAvailability.Check(Duplex, caps));
    }

    [Fact]
    public void Simplex_needs_a_feeder_and_uses_its_own_capabilities()
    {
        var noFeeder = new ScannerCapabilities("Glass", Colour300, null, null);
        var limitedFeeder = new ScannerCapabilities("Feeder", Colour300,
            new SourceCapabilities([ColorMode.RGB24], [150], ["image/jpeg"]), Colour300);

        Assert.Equal(PresetProblem.NoFeeder, PresetAvailability.Check(Simplex, noFeeder));
        Assert.Equal(PresetProblem.ResolutionNotSupported, PresetAvailability.Check(Simplex, limitedFeeder));
        Assert.Null(PresetAvailability.Check(Duplex, limitedFeeder));
    }

    [Fact]
    public void Page_by_page_needs_the_glass()
    {
        var sheetFed = new ScannerCapabilities("Sheet-fed", null, Colour300, Colour300);

        Assert.Equal(PresetProblem.NoGlass, PresetAvailability.Check(PageByPage, sheetFed));
    }

    [Fact]
    public void Duplex_needs_a_duplex_feeder()
    {
        var flatbed = new ScannerCapabilities("Flatbed", Colour300, Colour300, null);

        Assert.Equal(PresetProblem.NoDuplexFeeder, PresetAvailability.Check(Duplex, flatbed));
    }

    [Fact]
    public void Resolution_colour_and_format_must_be_supported()
    {
        var lowRes = new ScannerCapabilities("A", new SourceCapabilities([ColorMode.RGB24], [200], ["image/jpeg"]), null, null);
        var grey = new ScannerCapabilities("B", new SourceCapabilities([ColorMode.Grayscale8], [300], ["image/jpeg"]), null, null);
        var tiff = new ScannerCapabilities("C", new SourceCapabilities([ColorMode.RGB24], [300], ["image/tiff"]), null, null);

        Assert.Equal(PresetProblem.ResolutionNotSupported, PresetAvailability.Check(PageByPage, lowRes));
        Assert.Equal(PresetProblem.ColorModeNotSupported, PresetAvailability.Check(PageByPage, grey));
        Assert.Equal(PresetProblem.NoUsableFormat, PresetAvailability.Check(PageByPage, tiff));
    }
}
