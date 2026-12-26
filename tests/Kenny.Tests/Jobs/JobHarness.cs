using Kenny.Core;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;
using Kenny.Core.Paperless;
using Kenny.Tests.Data;
using Kenny.Tests.Escl;
using Kenny.Tests.Paperless;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kenny.Tests.Jobs;

/// <summary>
/// kenny's job services against the in-memory fake scanner, with short waits, a temporary data folder and a database of
/// its own in the test PostgreSQL (skipped without Docker).
/// </summary>
public sealed class JobHarness : IAsyncDisposable
{
    public const string ScannerName = "Fake";
    public const string PageByPage = "page-by-page";
    public const string Simplex = "simplex";
    public const string Duplex = "duplex";

    readonly TempFolder _data = new();
    readonly TestDatabase _database;
    readonly ServiceProvider _provider;
    bool _started;

    public JobHarness(ScanTimings? timings = null, Action<KennyOptions>? configure = null, params (string Key, string Value)[] scannerSettings)
        : this(TimeProvider.System, timings, configure, scannerSettings)
    {
    }

    public JobHarness(TimeProvider time, ScanTimings? timings, Action<KennyOptions>? configure, params (string Key, string Value)[] scannerSettings)
    {
        _database = PostgresFixture.Instance.CreateDatabase();
        Scanner = new FakeScannerFactory(scannerSettings.ToDictionary(s => s.Key, s => (string?)s.Value));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time);
        services.AddSingleton(timings ?? Fast);
        // Against the real Mistral (the live tests) the real timeouts apply: a chat with high reasoning takes minutes.
        var probe = new KennyOptions();
        configure?.Invoke(probe);
        var live = probe.Mistral.Url == new MistralOptions().Url;
        services.AddSingleton(live ? new MistralTimings() : new MistralTimings { RetryDelay = TimeSpan.FromMilliseconds(10), RequestTimeout = TimeSpan.FromSeconds(30), ChatRetryStep = TimeSpan.FromMilliseconds(10), ChatTimeout = TimeSpan.FromSeconds(30) });
        // Jitter of up to a second per retry would slow the tests; a fixed source that returns 0 keeps them fast and deterministic.
        services.AddSingleton<Random>(new ZeroRandom());
        // The Paperless client reads the fake Paperless; short waits keep its error tests fast.
        services.AddSingleton(new PaperlessTimings { RetryDelay = TimeSpan.FromMilliseconds(10), RequestTimeout = TimeSpan.FromSeconds(10) });
        services.AddOptions<KennyOptions>().Configure(o =>
        {
            o.Scanners.Add(new ScannerOptions { Name = ScannerName, Url = "http://localhost" });
            o.Presets.Add(new PresetOptions { Id = PageByPage, Label = "Page by page", Mode = ScanMode.PageByPage });
            o.Presets.Add(new PresetOptions { Id = Simplex, Label = "Simplex", Mode = ScanMode.Simplex });
            o.Presets.Add(new PresetOptions { Id = Duplex, Label = "Duplex", Mode = ScanMode.Duplex });
            o.Jobs.Folder = System.IO.Path.Combine(_data.Path, "jobs");
            o.Archive.Folder = ArchiveFolder;
            o.Transfer.Folder = System.IO.Path.Combine(_data.Path, "transfer");
            o.Mistral.KeyFile = System.IO.Path.Combine(_data.Path, "mistral_key");
            o.Paperless.Url = "http://paperless.test/";
            o.Paperless.TokenFile = System.IO.Path.Combine(_data.Path, "paperless_token");
            configure?.Invoke(o);
        });
        File.WriteAllText(System.IO.Path.Combine(_data.Path, "mistral_key"), "test-key");
        File.WriteAllText(System.IO.Path.Combine(_data.Path, "paperless_token"), FakePaperless.Token);
        services.AddSingleton(_database.Connection);
        services.AddKennyCore();
        services.AddHttpClient(EsclClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Scanner.Server.CreateHandler());
        services.AddHttpClient<PaperlessClient>().ConfigurePrimaryHttpMessageHandler(() => Paperless);
        _provider = services.BuildServiceProvider();
    }

    public static ScanTimings Fast { get; } = new()
    {
        BusyWait = TimeSpan.FromMilliseconds(300),
        BusyPoll = TimeSpan.FromMilliseconds(20),
        StallTimeout = TimeSpan.FromSeconds(10),
        PagePollInitial = TimeSpan.FromMilliseconds(10),
        PagePollMax = TimeSpan.FromMilliseconds(50),
    };

    public FakeScannerFactory Scanner { get; }

    /// <summary>The Paperless the client reads; empty until a test adds labels, fields or documents.</summary>
    public FakePaperless Paperless { get; } = new();

    public ReviewDrafts Drafts => _provider.GetRequiredService<ReviewDrafts>();
    public ReviewNavigator Navigator => _provider.GetRequiredService<ReviewNavigator>();
    public JobRunner Runner => _provider.GetRequiredService<JobRunner>();
    public JobStore Store => _provider.GetRequiredService<JobStore>();
    public JobFolders Folders => _provider.GetRequiredService<JobFolders>();
    public EsclClient Client => new(Scanner.CreateClient());
    public string ArchiveFolder => System.IO.Path.Combine(_data.Path, "archive");

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs the start-up work (database, recovery, retention). Tests that seed jobs call it afterwards.</summary>
    public async Task<JobHarness> StartAsync()
    {
        await EnsureTestAccountAsync();
        await ((IHostedService)Runner).StartAsync(Ct);
        _started = true;
        return this;
    }

    public async Task StopAsync()
    {
        await ((IHostedService)Runner).StopAsync(Ct);
        _started = false;
    }

    /// <summary>Creates the jobs folder without the start-up work, for seeding. The database is migrated already.</summary>
    public async Task PrepareAsync()
    {
        await EnsureTestAccountAsync();
        Folders.EnsureRoot();
    }

    /// <summary>This harness's database, for tests that read it directly.</summary>
    public KennyDb Database() => _database.CreateDbContext();

    /// <summary>The synthetic context of the parity tests.</summary>
    public static string ParityContext => System.IO.Path.Combine(AppContext.BaseDirectory, "Rules", "Parity", "context.json");

    public Kenny.Core.Ai.MetadataAnalyzer Analyzer => _provider.GetRequiredService<Kenny.Core.Ai.MetadataAnalyzer>();

    public Kenny.Core.Ai.AiTaskChat Tasks => _provider.GetRequiredService<Kenny.Core.Ai.AiTaskChat>();

    public Kenny.Core.Ai.Spending Spending => _provider.GetRequiredService<Kenny.Core.Ai.Spending>();
    public JobProcessor Processor => _provider.GetRequiredService<JobProcessor>();
    public PdfIntake PdfIntake => _provider.GetRequiredService<PdfIntake>();
    public Kenny.Core.Archive.ArchiveBlobStore Archive => _provider.GetRequiredService<Kenny.Core.Archive.ArchiveBlobStore>();
    public string ArchiveRoot => System.IO.Path.Combine(_data.Path, "archive");
    public T GetRequired<T>() where T : notnull => _provider.GetRequiredService<T>();
    public Kenny.Core.Access.SignInService SignIn => _provider.GetRequiredService<Kenny.Core.Access.SignInService>();
    public Kenny.Core.Access.AccountService Accounts => _provider.GetRequiredService<Kenny.Core.Access.AccountService>();
    public PaperlessClient PaperlessClient => _provider.GetRequiredService<PaperlessClient>();
    public DocumentReader Documents => _provider.GetRequiredService<DocumentReader>();

    public async Task<SignedInUser> TestUserAsync()
    {
        await using var db = Database();
        var account = await db.Accounts.SingleAsync(a => a.NormalizedUsername == "TESTER", Ct);
        return new SignedInUser(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);
    }

    public void RemoveMistralKey() => File.Delete(System.IO.Path.Combine(_data.Path, "mistral_key"));

    /// <summary>Waits until the job leaves <see cref="JobState.Processing"/> and returns it.</summary>
    public async Task<Job> WaitForProcessingAsync(string jobId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            var job = await Store.GetAsync(jobId, Ct);
            if (job is { State: not JobState.Processing })
                return job;
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("Processing did not end.");
    }

    /// <summary>Scans with the given preset, finishes manual capture and waits for processing.</summary>
    public async Task<Job> ScanAndProcessAsync(string preset = PageByPage)
    {
        var id = await StartJobAsync(preset);
        if ((await WaitForScanAsync(id)).State == JobState.Scanning)
            Assert.Equal(JobCommandResult.Accepted, await Runner.FinishScanningAsync(id, Ct));
        return await WaitForProcessingAsync(id);
    }

    /// <summary>Waits until no scan of the job is running and returns it.</summary>
    public async Task<Job> WaitForScanAsync(string jobId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var job = await Store.GetAsync(jobId, Ct);
            if (job is { Scanning: false })
                return job;
            await Task.Delay(20, Ct);
        }
        throw new TimeoutException("The scan did not end.");
    }

    /// <summary>A job waiting in review with a synthetic PDF and the given draft, without scanning or processing.</summary>
    public async Task<string> SeedReviewAsync(ReviewDraft draft, string? mistralText = null, byte[]? pdf = null)
    {
        await EnsureTestAccountAsync();
        var id = JobFolders.NewId();
        Folders.Create(id);
        await Store.AddAsync(new Job { Id = id, User = "tester", Scanner = ScannerName, Preset = PageByPage, State = JobState.Review, Pages = 1, Created = DateTimeOffset.UtcNow, Updated = DateTimeOffset.UtcNow }, Ct);
        await Folders.WritePageAsync(id, 1, [1, 2, 3], "image/jpeg", Ct);
        await Folders.WriteTextAsync(id, JobFolders.PagesJson,
            """[{"Number":1,"SkewAngle":0,"Deskewed":false,"DarkShare":0.04,"Blank":false}]""", Ct);
        await Folders.WriteAsync(id, JobFolders.EnhancedPage(1), [4, 5, 6], Ct);
        await Folders.WriteAsync(id, JobFolders.DocumentPdf, pdf ?? SyntheticPdf(id), Ct);
        await Folders.WriteTextAsync(id, JobFolders.TesseractPagesJson,
            """[{"Number":1,"SourcePage":1,"Text":"Synthetischer Tesseract-Text"}]""", Ct);
        await Folders.WriteTextAsync(id, JobFolders.TesseractText, "Synthetischer Tesseract-Text", Ct);
        if (mistralText is not null)
        {
            await Folders.WriteTextAsync(id, JobFolders.MistralText, mistralText, Ct);
            await Folders.WriteTextAsync(id, JobFolders.MistralPagesJson,
                System.Text.Json.JsonSerializer.Serialize(new[] { new OcrPage(1, 1, mistralText) }), Ct);
        }
        Assert.Equal(DraftSaveStatus.Saved, (await Drafts.SaveAsync(id, draft, Ct)).Status);
        return id;
    }

    /// <summary>Bytes that stand for a PDF; nothing in the tests reads them as one.</summary>
    public static byte[] SyntheticPdf(string seed) => System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 synthetic " + seed);

    public async Task<string> StartJobAsync(string preset = PageByPage)
    {
        var start = await Runner.StartAsync("tester", ScannerName, preset, Ct);
        Assert.Equal(JobCommandResult.Accepted, start.Result);
        return start.JobId ?? throw new InvalidOperationException("No job ID.");
    }

    async Task EnsureTestAccountAsync()
    {
        await using var db = Database();
        if (await db.Accounts.AnyAsync(a => a.NormalizedUsername == "TESTER", Ct))
            return;
        var now = DateTimeOffset.UtcNow;
        db.Accounts.Add(new Kenny.Core.Access.Account
        {
            Username = "tester",
            NormalizedUsername = "TESTER",
            DisplayName = "Test User",
            PasswordHash = "synthetic",
            SecurityStamp = "synthetic",
            Created = now,
            Changed = now,
        });
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_started)
            await ((IHostedService)Runner).StopAsync(CancellationToken.None);
        await _provider.DisposeAsync();
        _database.Dispose();
        await Scanner.DisposeAsync();
        Paperless.Dispose();
        _data.Dispose();
    }

    sealed class ZeroRandom : Random
    {
        public override double NextDouble() => 0;
    }
}
