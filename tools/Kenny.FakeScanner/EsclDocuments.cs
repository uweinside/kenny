using System.Xml.Linq;

namespace Kenny.FakeScanner;

/// <summary>Builds the eSCL XML documents the fake scanner serves.</summary>
public static class EsclDocuments
{
    static readonly XNamespace Scan = "http://schemas.hp.com/imaging/escl/2011/05/03";
    static readonly XNamespace Pwg = "http://www.pwg.org/schemas/2010/12/sm";

    public static string Capabilities(FakeScannerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var root = new XElement(Scan + "ScannerCapabilities",
            new XAttribute(XNamespace.Xmlns + "scan", Scan),
            new XAttribute(XNamespace.Xmlns + "pwg", Pwg),
            new XElement(Pwg + "Version", "2.63"),
            new XElement(Pwg + "MakeAndModel", profile.MakeAndModel));

        if (profile.Platen)
            root.Add(new XElement(Scan + "Platen", InputCaps(Scan + "PlatenInputCaps", profile)));

        if (profile.Adf)
        {
            var adf = new XElement(Scan + "Adf", InputCaps(Scan + "AdfSimplexInputCaps", profile));
            if (profile.Duplex && !profile.DuplexAsOption)
                adf.Add(InputCaps(Scan + "AdfDuplexInputCaps", profile));
            var options = new XElement(Scan + "AdfOptions", new XElement(Scan + "AdfOption", "DetectPaperLoaded"));
            if (profile.Duplex && profile.DuplexAsOption)
                options.Add(new XElement(Scan + "AdfOption", "Duplex"));
            adf.Add(options);
            root.Add(adf);
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root).ToString();
    }

    public static string Status(FakeScannerProfile profile, FakeJobs? jobs = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        // A configured state other than Idle wins; otherwise the jobs decide.
        var state = profile.State != "Idle" ? profile.State : jobs?.AnyProcessing == true ? "Processing" : "Idle";
        var root = new XElement(Scan + "ScannerStatus",
            new XAttribute(XNamespace.Xmlns + "scan", Scan),
            new XAttribute(XNamespace.Xmlns + "pwg", Pwg),
            new XElement(Pwg + "Version", "2.63"),
            new XElement(Pwg + "State", state));
        if (profile.Adf)
        {
            var adf = jobs?.Jammed == true ? "ScannerAdfJam"
                : profile.AdfState != "ScannerAdfLoaded" ? profile.AdfState
                : profile.PagesInFeeder > 0 ? "ScannerAdfLoaded" : "ScannerAdfEmpty";
            root.Add(new XElement(Scan + "AdfState", adf));
        }
        if (jobs is not null)
        {
            root.Add(new XElement(Scan + "Jobs", jobs.All.Select(j => new XElement(Scan + "JobInfo",
                new XElement(Pwg + "JobUri", "/eSCL/ScanJobs/" + j.Id),
                new XElement(Pwg + "JobUuid", j.Id),
                new XElement(Pwg + "ImagesCompleted", j.Delivered),
                new XElement(Pwg + "JobState", j.State)))));
        }
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root).ToString();
    }

    static XElement InputCaps(XName name, FakeScannerProfile profile) =>
        new(name,
            new XElement(Scan + "MinWidth", 16),
            new XElement(Scan + "MaxWidth", 2550),
            new XElement(Scan + "MinHeight", 16),
            new XElement(Scan + "MaxHeight", 3508),
            new XElement(Scan + "SettingProfiles",
                new XElement(Scan + "SettingProfile",
                    new XElement(Scan + "ColorModes", profile.ColorModesOrDefault.Select(m => new XElement(Scan + "ColorMode", m))),
                    new XElement(Scan + "DocumentFormats", profile.FormatsOrDefault.SelectMany(f => new[]
                    {
                        new XElement(Pwg + "DocumentFormat", f),
                        new XElement(Scan + "DocumentFormatExt", f),
                    })),
                    new XElement(Scan + "SupportedResolutions",
                        new XElement(Scan + "DiscreteResolutions", profile.ResolutionsOrDefault.Select(r =>
                            new XElement(Scan + "DiscreteResolution",
                                new XElement(Scan + "XResolution", r),
                                new XElement(Scan + "YResolution", r)))))),
                new XElement(Scan + "SupportedIntents",
                    new XElement(Scan + "Intent", "Document"),
                    new XElement(Scan + "Intent", "Photo"))));
}
