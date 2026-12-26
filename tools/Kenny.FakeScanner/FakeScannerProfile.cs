namespace Kenny.FakeScanner;

/// <summary>
/// What the simulated scanner offers, bound from the configuration section <c>FakeScanner</c>.
/// The defaults describe a device with glass and a duplex feeder, so all default presets can be exercised.
/// The HP LaserJet Pro MFP 3102fdw has no duplex feeder: <c>--FakeScanner:Duplex=false</c> (real answer in tests/Kenny.Tests/Escl/Fixtures).
/// </summary>
public sealed class FakeScannerProfile
{
    public const string Section = "FakeScanner";

    public string MakeAndModel { get; set; } = "Kenny Fake Scanner";
    public bool Platen { get; set; } = true;
    public bool Adf { get; set; } = true;
    public bool Duplex { get; set; } = true;

    /// <summary>Announce duplex as an ADF option instead of separate duplex capabilities, as some devices do.</summary>
    public bool DuplexAsOption { get; set; }

    // Collections are null by default: the configuration binder appends to non-empty defaults instead of replacing them.
    public IList<int>? Resolutions { get; init; }
    public IList<string>? ColorModes { get; init; }
    public IList<string>? Formats { get; init; }

    /// <summary>PWG state reported by ScannerStatus: Idle, Processing, Stopped, …</summary>
    public string State { get; set; } = "Idle";

    /// <summary>Feeder state reported by ScannerStatus: ScannerAdfLoaded, ScannerAdfEmpty, ScannerAdfJam, …</summary>
    public string AdfState { get; set; } = "ScannerAdfLoaded";

    /// <summary>Sheets in the feeder. A feeder job delivers this many pages, twice as many for duplex; 0 means empty.</summary>
    public int PagesInFeeder { get; set; } = 3;

    /// <summary>The feeder jams after delivering this many pages; 0 means never.</summary>
    public int JamAfterPage { get; set; }

    /// <summary>Milliseconds before each page is ready; NextDocument answers 503 meanwhile.</summary>
    public int PageDelayMs { get; set; }

    /// <summary>Refuse new jobs with 503, as a busy scanner does.</summary>
    public bool Busy { get; set; }

    /// <summary>Milliseconds the scanner still reports Processing after a job, as the HP does.</summary>
    public int SettleMs { get; set; }

    public IEnumerable<int> ResolutionsOrDefault => Resolutions is { Count: > 0 } r ? r : [100, 200, 300, 600];
    public IEnumerable<string> ColorModesOrDefault => ColorModes is { Count: > 0 } c ? c : ["BlackAndWhite1", "Grayscale8", "RGB24"];
    public IEnumerable<string> FormatsOrDefault => Formats is { Count: > 0 } f ? f : ["application/pdf", "image/jpeg"];
}
