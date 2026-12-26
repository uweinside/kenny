using Kenny.Core.Configuration;
using Kenny.Core.Escl;

namespace Kenny.Tests.Escl;

/// <summary>Parser tests against capability answers of real devices, with identifying values removed.</summary>
public sealed class RealDeviceTests
{
    static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Escl", "Fixtures", name));

    [Fact]
    public void Hp_3102fdw_has_glass_and_a_one_sided_feeder_without_duplex()
    {
        var caps = EsclParser.ParseCapabilities(Fixture("hp-laserjet-pro-mfp-3102fdw-capabilities.xml"));

        Assert.Equal("HP LaserJet Pro MFP 3102fdw", caps.MakeAndModel);

        Assert.NotNull(caps.Platen);
        Assert.Equal([75, 100, 150, 200, 300, 400, 600, 1200], caps.Platen.Resolutions);
        Assert.Equivalent(new[] { ColorMode.BlackAndWhite1, ColorMode.Grayscale8, ColorMode.RGB24 }, caps.Platen.ColorModes, strict: true);
        Assert.Contains("image/jpeg", caps.Platen.DocumentFormats);
        Assert.Contains("application/pdf", caps.Platen.DocumentFormats);

        Assert.NotNull(caps.AdfSimplex);
        Assert.Equal([75, 100, 150, 200, 300], caps.AdfSimplex.Resolutions);

        Assert.Null(caps.AdfDuplex);
    }

    [Fact]
    public void Hp_3102fdw_supports_glass_and_simplex_but_not_duplex()
    {
        var caps = EsclParser.ParseCapabilities(Fixture("hp-laserjet-pro-mfp-3102fdw-capabilities.xml"));

        Assert.Null(PresetAvailability.Check(new PresetOptions { Id = "page-by-page", Mode = ScanMode.PageByPage }, caps));
        Assert.Null(PresetAvailability.Check(new PresetOptions { Id = "simplex", Mode = ScanMode.Simplex }, caps));
        Assert.Equal(PresetProblem.NoDuplexFeeder, PresetAvailability.Check(new PresetOptions { Id = "duplex", Mode = ScanMode.Duplex }, caps));
    }
}
