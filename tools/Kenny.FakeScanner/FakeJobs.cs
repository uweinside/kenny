using System.Collections.Concurrent;
using System.Xml.Linq;

namespace Kenny.FakeScanner;

/// <summary>Scan jobs of the fake scanner, in memory.</summary>
public sealed class FakeJobs(TimeProvider time)
{
    readonly ConcurrentDictionary<string, Job> _jobs = new();
    DateTimeOffset _settledAt = DateTimeOffset.MinValue;

    public bool Jammed { get; private set; }

    public bool AnyProcessing => _jobs.Values.Any(j => j.State == "Processing") || time.GetUtcNow() < _settledAt;

    public IEnumerable<Job> All => _jobs.Values;

    /// <summary>Creates a job from a ScanSettings document; null when the document is not usable.</summary>
    public Job? Create(string settingsXml, FakeScannerProfile profile)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(settingsXml);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
        string? Value(string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

        var feeder = Value("InputSource") == "Feeder";
        var duplex = feeder && Value("Duplex") == "true";
        var pages = feeder ? profile.PagesInFeeder * (duplex ? 2 : 1) : 1;
        var resolution = int.TryParse(Value("XResolution"), out var r) && r is >= 75 and <= 1200 ? r : 300;
        var job = new Job(Guid.NewGuid().ToString(), feeder, duplex, pages, resolution, Value("ColorMode") ?? "RGB24")
        {
            ReadyAt = time.GetUtcNow().AddMilliseconds(profile.PageDelayMs),
        };
        _jobs[job.Id] = job;
        return job;
    }

    public Job? Get(string id) => _jobs.TryGetValue(id, out var job) ? job : null;

    public void Finish(Job job, string state, FakeScannerProfile profile)
    {
        job.State = state;
        _settledAt = time.GetUtcNow().AddMilliseconds(profile.SettleMs);
    }

    public void Jam(Job job, FakeScannerProfile profile)
    {
        Jammed = true;
        Finish(job, "Aborted", profile);
    }

    public sealed class Job(string id, bool feeder, bool duplex, int pages, int resolution, string colorMode)
    {
        public string Id { get; } = id;
        public bool Feeder { get; } = feeder;
        public bool Duplex { get; } = duplex;
        public int Pages { get; } = pages;
        public int Resolution { get; } = resolution;
        public string ColorMode { get; } = colorMode;
        public int Delivered { get; set; }
        public string State { get; set; } = "Processing";
        public DateTimeOffset ReadyAt { get; set; }
    }
}
