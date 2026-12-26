using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using ImageMagick;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class PwaTests
{
    static readonly IReadOnlyDictionary<string, string?> Settings = new Dictionary<string, string?>
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };

    static readonly string[] PublicShellAssets =
    [
        "/offline.html",
        "/img/pwa-192.png",
        "/img/pwa-512.png",
        "/img/pwa-maskable-512.png",
    ];

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Manifest_declares_standalone_kenny_and_available_branding()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var manifest = await client.GetAsync(new Uri("/manifest.webmanifest", UriKind.Relative), Ct);
        var html = await client.GetStringAsync(new Uri("/sign-in", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        Assert.Equal("application/manifest+json", manifest.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Kenny needs", await client.GetStringAsync(new Uri("/offline.html", UriKind.Relative), Ct), StringComparison.Ordinal);
        var document = await new HtmlParser().ParseDocumentAsync(html, Ct);
        Assert.NotNull(document.QuerySelector("link[rel='manifest'][href*='manifest']"));
        Assert.NotNull(document.QuerySelector("link[rel='apple-touch-icon'][sizes='180x180']"));
        Assert.NotNull(document.QuerySelector("[data-pwa-install]"));
        Assert.NotNull(document.QuerySelector("script[src*='pwa']"));

        using var json = JsonDocument.Parse(await manifest.Content.ReadAsStringAsync(Ct));
        var root = json.RootElement;
        Assert.Equal("/", root.GetProperty("id").GetString());
        Assert.Equal("Kenny", root.GetProperty("name").GetString());
        Assert.Equal("Kenny", root.GetProperty("short_name").GetString());
        Assert.Equal("/", root.GetProperty("start_url").GetString());
        Assert.Equal("/", root.GetProperty("scope").GetString());
        Assert.Equal("standalone", root.GetProperty("display").GetString());
        Assert.Equal("#111820", root.GetProperty("theme_color").GetString());
        Assert.Equal("#fbf6ef", root.GetProperty("background_color").GetString());

        var icons = root.GetProperty("icons").EnumerateArray().ToArray();
        Assert.Contains(icons, icon => icon.GetProperty("sizes").GetString() == "192x192" && icon.GetProperty("purpose").GetString() == "any");
        Assert.Contains(icons, icon => icon.GetProperty("sizes").GetString() == "512x512" && icon.GetProperty("purpose").GetString() == "any");
        Assert.Contains(icons, icon => icon.GetProperty("sizes").GetString() == "512x512" && icon.GetProperty("purpose").GetString() == "maskable");
        foreach (var icon in icons)
        {
            var path = icon.GetProperty("src").GetString();
            var size = int.Parse(icon.GetProperty("sizes").GetString()!.Split('x')[0], System.Globalization.CultureInfo.InvariantCulture);
            using var response = await client.GetAsync(new Uri(path!, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
            using var image = new MagickImage(await response.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal((uint)size, image.Width);
            Assert.Equal((uint)size, image.Height);
        }
    }

    [Fact]
    public async Task Service_worker_caches_only_the_explicit_public_shell()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri("/service-worker.js", UriKind.Relative), Ct);
        var worker = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("/", Assert.Single(response.Headers.GetValues("Service-Worker-Allowed")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(PublicShellAssets, CachedAssetPaths(worker));
        Assert.Contains("cache.put(path, response)", worker, StringComparison.Ordinal);
        Assert.Contains("request.mode === \"navigate\"", worker, StringComparison.Ordinal);
        Assert.Contains("await fetch(request)", worker, StringComparison.Ordinal);
        Assert.Contains("response.status === 502", worker, StringComparison.Ordinal);
        Assert.Contains("response.status === 503", worker, StringComparison.Ordinal);
        Assert.Contains("response.status === 504", worker, StringComparison.Ordinal);
        Assert.Contains("caches.match(OFFLINE_URL)", worker, StringComparison.Ordinal);
        Assert.Contains("caches.delete(name)", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("cache.put(request", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("skipWaiting", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("controllerchange", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("api", worker, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("archive", worker, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/jobs", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("/research", worker, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_worker_cache_identity_changes_with_the_build()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        await using var first = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton(new Kenny.Web.BuildInformation(null, "first-build"))));
        await using var second = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton(new Kenny.Web.BuildInformation(null, "second-build"))));
        using var firstClient = first.CreateClient();
        using var secondClient = second.CreateClient();

        var firstWorker = await firstClient.GetStringAsync(new Uri("/service-worker.js", UriKind.Relative), Ct);
        var secondWorker = await secondClient.GetStringAsync(new Uri("/service-worker.js", UriKind.Relative), Ct);

        Assert.NotEqual(CacheName(firstWorker), CacheName(secondWorker));
    }

    [Fact]
    public async Task Private_navigation_remains_protected_while_pwa_shell_is_public()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var path in PublicShellAssets.Append("/manifest.webmanifest").Append("/service-worker.js"))
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var deepLink = await client.GetAsync(new Uri("/research?document=private", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, deepLink.StatusCode);
        Assert.StartsWith("/sign-in?ReturnUrl=", deepLink.Headers.Location?.PathAndQuery ?? "", StringComparison.Ordinal);
    }

    static string[] CachedAssetPaths(string worker)
    {
        var match = Regex.Match(worker, "const STATIC_ASSETS = \\[(?<assets>.*?)\\];", RegexOptions.Singleline);
        Assert.True(match.Success);
        return [.. Regex.Matches(match.Groups["assets"].Value, "\"(?<path>.*?)\"").Select(item => item.Groups["path"].Value)];
    }

    static string CacheName(string worker)
    {
        var match = Regex.Match(worker, "const CACHE_NAME = CACHE_PREFIX \\+ \"(?<version>.*?)\";");
        Assert.True(match.Success);
        return match.Groups["version"].Value;
    }
}
