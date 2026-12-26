using System.Net;
using AngleSharp.Html.Parser;
using Kenny.Core.Escl;
using Kenny.Tests.Escl;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Web;

public sealed class StartupTests
{
    static readonly Dictionary<string, string?> Prototype = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:Engine"] = "Compare",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };

    [Fact]
    public async Task Health_endpoint_answers()
    {
        await using var app = new KennyWebFactory(Prototype);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_fails_without_writable_storage_while_liveness_still_answers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var archive = Path.Combine(folder.Path, "archive");
        var settings = new Dictionary<string, string?>(Prototype) { ["Kenny:Archive:Folder"] = archive };
        await using var app = new KennyWebFactory(settings, signedIn: false);
        using var client = app.CreateClient();

        using var ready = await client.GetAsync(new Uri("/readyz", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        // A file where the archive folder belongs: nothing can be written there.
        Directory.Delete(archive, recursive: true);
        await File.WriteAllTextAsync(archive, "synthetic", ct);

        using var unready = await client.GetAsync(new Uri("/readyz", UriKind.Relative), ct);
        using var alive = await client.GetAsync(new Uri("/healthz", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
    }

    [Fact]
    public void Kenny_refuses_to_start_with_mistral_ocr_before_retention_is_confirmed()
    {
        var settings = new Dictionary<string, string?>(Prototype) { ["Kenny:Ocr:Engine"] = "Mistral" };
        using var app = new KennyWebFactory(settings);

        var ex = Assert.Throws<OptionsValidationException>(() => app.CreateClient());

        Assert.Contains(ex.Failures, f => f.Contains("MistralRetentionConfirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Home_page_places_the_scanner_setup_link_in_the_action_row_when_no_scanner_is_configured()
    {
        await using var app = new KennyWebFactory(Prototype);
        using var client = app.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), ct);
        var document = await new HtmlParser().ParseDocumentAsync(html, ct);
        var scan = Assert.Single(document.QuerySelectorAll("section[aria-labelledby='scan-paper']"));

        Assert.Equal(5, scan.Children.Length);
        Assert.NotNull(scan.Children[4].QuerySelector("a[href='settings/scanners']"));
        using var settings = await client.GetAsync(new Uri("/settings/scanners", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
    }

    [Fact]
    public async Task Home_page_shows_the_presets_of_the_fake_scanner()
    {
        await using var scanner = new FakeScannerFactory(new Dictionary<string, string?> { ["Platen"] = "false" });
        var settings = new Dictionary<string, string?>(Prototype)
        {
            ["Kenny:Scanners:0:Name"] = "Test scanner",
            ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
        };
        await using var app = new KennyWebFactory(settings, scanner);
        using var client = app.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Contains("How can Kenny help?", html, StringComparison.Ordinal);
        Assert.DoesNotContain("What shall we fetch today?", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Fetch that paper", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Prototype – scan test documents only", html, StringComparison.Ordinal);
        Assert.Contains("Search archive", html, StringComparison.Ordinal);
        Assert.Contains("Kenny Fake Scanner", html, StringComparison.Ordinal);
        Assert.Contains("This scanner has no glass.", html, StringComparison.Ordinal);
        Assert.Contains("Scan from feeder (one-sided)", html, StringComparison.Ordinal);
        Assert.Contains("Scan from feeder (two-sided)", html, StringComparison.Ordinal);
        Assert.Contains("Scan options", html, StringComparison.Ordinal);
        var document = await new HtmlParser().ParseDocumentAsync(html, TestContext.Current.CancellationToken);
        var actions = document.QuerySelectorAll("main section.card");
        Assert.Equal(3, actions.Length);
        Assert.Equal("Scan", actions[0].QuerySelector("h2")?.TextContent);
        Assert.Equal("Upload", actions[1].QuerySelector("h2")?.TextContent);
        Assert.Equal("Research", actions[2].QuerySelector("h2")?.TextContent);
        Assert.Single(actions[2].QuerySelectorAll("a[href='research']"));
        var actionGrid = Assert.Single(document.QuerySelectorAll("main > div.grid"));
        Assert.Contains("grid-cols-1", actionGrid.ClassList);
        Assert.Contains("md:grid-cols-3", actionGrid.ClassList);
        foreach (var action in actions)
        {
            Assert.Contains("h-full", action.ClassList);
            Assert.Contains("md:row-span-5", action.ClassList);
            Assert.Contains("md:grid-rows-subgrid", action.ClassList);
            var illustration = Assert.Single(action.QuerySelectorAll("img"));
            Assert.Contains("h-48", illustration.ClassList);
            Assert.Contains("sm:h-52", illustration.ClassList);
        }
        Assert.True(Assert.Single(document.QuerySelectorAll("#pdf-intake-about")).HasAttribute("hidden"));
        var upload = Assert.Single(document.QuerySelectorAll("#pdf-intake > button[type=submit]"));
        Assert.True(upload.HasAttribute("hidden"));
        foreach (var name in new[] { "kenny-scan", "kenny-upload", "kenny-research" })
        {
            var image = Assert.Single(document.QuerySelectorAll($"img[src*='{name}']"));
            var source = Assert.IsType<string>(image.GetAttribute("src"));
            using var response = await client.GetAsync(new Uri("/" + source, UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Home_waits_for_scanner_preparation_before_rendering(bool enhancedNavigation)
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scanner = new FakeScannerFactory(new Dictionary<string, string?>());
        var settings = new Dictionary<string, string?>(Prototype)
        {
            ["Kenny:Scanners:0:Name"] = "Test scanner",
            ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
        };
        await using var app = new KennyWebFactory(settings, scanner);
        await using var delayed = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(EsclClientFactory.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new DelayedScannerHandler(scanner.Server.CreateHandler(), started, release))));
        using var client = delayed.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        if (enhancedNavigation)
            request.Headers.Add("blazor-enhanced-nav", "allow");
        var responseTask = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.NotSame(responseTask, await Task.WhenAny(responseTask, Task.Delay(250, ct)));
        }
        finally
        {
            release.TrySetResult();
        }

        using var response = await responseTask;
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Kenny Fake Scanner", html, StringComparison.Ordinal);
        Assert.Contains("Choose PDFs", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Checking scanners", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_page_reports_an_unreachable_scanner()
    {
        var settings = new Dictionary<string, string?>(Prototype)
        {
            ["Kenny:Scanners:0:Name"] = "Gone",
            ["Kenny:Scanners:0:Url"] = "http://127.0.0.1:9",
        };
        await using var app = new KennyWebFactory(settings);
        using var client = app.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Contains("Scanner not reachable.", html, StringComparison.Ordinal);
        Assert.Contains("Can't reach the scanner", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_selects_the_only_supported_preset_without_showing_feeder_state_for_glass()
    {
        await using var scanner = new FakeScannerFactory(new Dictionary<string, string?>
        {
            ["Adf"] = "false",
            ["AdfState"] = "ScannerAdfEmpty",
        });
        var settings = new Dictionary<string, string?>(Prototype)
        {
            ["Kenny:Scanners:0:Name"] = "Test scanner",
            ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
        };
        await using var app = new KennyWebFactory(settings, scanner);
        using var client = app.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        var quickAction = html.IndexOf("Scan from glass", StringComparison.Ordinal);
        var options = html.IndexOf("Scan options", StringComparison.Ordinal);
        Assert.True(quickAction >= 0 && options > quickAction);
        Assert.DoesNotContain("feeder empty", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("This scanner has no duplex feeder.", html, StringComparison.Ordinal);
        Assert.Contains("This scanner has no single-sided feeder.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_offers_glass_and_one_sided_feeder_for_a_simplex_scanner()
    {
        await using var scanner = new FakeScannerFactory(new Dictionary<string, string?> { ["Duplex"] = "false" });
        var settings = new Dictionary<string, string?>(Prototype)
        {
            ["Kenny:Scanners:0:Name"] = "Test scanner",
            ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
        };
        await using var app = new KennyWebFactory(settings, scanner);
        using var client = app.CreateClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Contains("Glass - page by page", html, StringComparison.Ordinal);
        Assert.Contains("Scan from glass", html, StringComparison.Ordinal);
        Assert.Contains("Feeder - one-sided", html, StringComparison.Ordinal);
        Assert.Contains("Scan from feeder (one-sided)", html, StringComparison.Ordinal);
        Assert.Contains("Feeder - two-sided", html, StringComparison.Ordinal);
        Assert.Contains("This scanner has no duplex feeder.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Scan from feeder (two-sided)", html, StringComparison.Ordinal);
    }

    sealed class DelayedScannerHandler(HttpMessageHandler inner, TaskCompletionSource started, TaskCompletionSource release)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
