using Bunit;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Settings;
using Kenny.Tests.Escl;
using Kenny.Tests.Jobs;
using Kenny.Web.Components.Pages.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Web;

public sealed class ScannerSettingsTests
{
    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_probed_scanner_is_saved_applied_immediately_and_survives_a_restart()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();
        var monitor = app.Services.GetRequiredService<IOptionsMonitor<KennyOptions>>();

        var probe = await settings.ProbeAsync("192.0.2.10", "", false, "/eSCL", Ct);
        Assert.True(probe.Succeeded);
        Assert.NotNull(probe.Scanner?.Capabilities?.Platen);
        var saved = await settings.SaveAsync("192.0.2.10", "", false, "Office", null, settings.Snapshot, TestUser.Username, Ct);

        Assert.True(saved.Succeeded);
        Assert.Equal("Office", Assert.Single(monitor.CurrentValue.Scanners).Name);
        Assert.NotNull(Assert.Single(monitor.CurrentValue.Scanners).Capabilities?.AdfSimplex);
        using var restarted = new SettingsStore(app.Services.GetRequiredService<IDbContextFactory<KennyDb>>(), TimeProvider.System, NullLogger<SettingsStore>.Instance);
        var persisted = Assert.Single(restarted.Scanners!); // The scanner list was just saved.
        Assert.Equal("Office", persisted.Name);
        Assert.Equal(probe.Scanner?.Capabilities?.MakeAndModel, persisted.Capabilities?.MakeAndModel);
        Assert.NotEmpty(persisted.Capabilities!.Platen!.Resolutions); // The fake scanner advertises glass resolutions.

        using var client = app.CreateClient();
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("Office", home, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_configuration_is_preserved_then_an_empty_saved_list_stays_empty()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>
        {
            ["Kenny:Scanners:0:Name"] = "Existing",
            ["Kenny:Scanners:0:Url"] = "http://192.0.2.11",
            ["Kenny:Scanners:0:EsclRoot"] = "/custom",
        }, fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();
        Assert.Equal("/custom", Assert.Single(settings.Scanners).EsclRoot);

        Assert.True((await settings.SaveAsync("192.0.2.12", "8080", false, "New", null, settings.Snapshot, TestUser.Username, Ct)).Succeeded);
        Assert.Equal(2, settings.Scanners.Count);
        Assert.Equal("/custom", settings.Scanners.Single(s => s.Name == "Existing").EsclRoot);
        Assert.True((await settings.RemoveAsync("Existing", settings.Snapshot, TestUser.Username, Ct)).Succeeded);
        Assert.True((await settings.RemoveAsync("New", settings.Snapshot, TestUser.Username, Ct)).Succeeded);

        Assert.Empty(settings.Scanners);
        using var restarted = new SettingsStore(app.Services.GetRequiredService<IDbContextFactory<KennyDb>>(), TimeProvider.System, NullLogger<SettingsStore>.Instance);
        Assert.Empty(restarted.Scanners!); // The explicitly saved empty list overrides configured scanners.
    }

    [Fact]
    public async Task Invalid_addresses_failed_probes_and_duplicate_or_stale_edits_do_not_overwrite_settings()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();
        Assert.Equal(ScannerSettingsProblem.InvalidAddress, (await settings.ProbeAsync("https://192.0.2.10", "", false, "/eSCL", Ct)).Problem);
        Assert.Equal(ScannerSettingsProblem.InvalidAddress, (await settings.ProbeAsync("192.0.2.10", "65536", false, "/eSCL", Ct)).Problem);

        var stale = settings.Snapshot;
        Assert.True((await settings.SaveAsync("192.0.2.10", "", false, "Office", null, stale, TestUser.Username, Ct)).Succeeded);
        Assert.Equal(ScannerSettingsProblem.Changed, (await settings.SaveAsync("192.0.2.11", "", false, "Other", null, stale, TestUser.Username, Ct)).Problem);
        Assert.Equal(ScannerSettingsProblem.DuplicateName, (await settings.SaveAsync("192.0.2.11", "", false, "office", null, settings.Snapshot, TestUser.Username, Ct)).Problem);
        Assert.Equal(ScannerSettingsProblem.DuplicateAddress, (await settings.SaveAsync("192.0.2.10", "", false, "Other", null, settings.Snapshot, TestUser.Username, Ct)).Problem);
        Assert.Single(settings.Scanners);
    }

    [Fact]
    public async Task Ipv6_and_an_explicit_https_port_are_preserved()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();

        var result = await settings.SaveAsync("2001:db8::1", "8443", true, "IPv6", null, settings.Snapshot, TestUser.Username, Ct);

        Assert.True(result.Succeeded);
        Assert.Equal("https://[2001:db8::1]:8443", Assert.Single(settings.Scanners).Url);
    }

    [Fact]
    public async Task An_unreachable_scanner_does_not_replace_a_saved_configuration()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>
        {
            ["Kenny:Scanners:0:Name"] = "Existing",
            ["Kenny:Scanners:0:Url"] = "http://192.0.2.11",
        });
        var services = new ServiceCollection();
        services.AddHttpClient(EsclClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new UnreachableHandler());
        using var provider = services.BuildServiceProvider();
        var probe = new ScannerProbe(new EsclClientFactory(provider.GetRequiredService<IHttpClientFactory>()), NullLogger<ScannerProbe>.Instance);
        var settings = new ScannerSettings(
            app.Services.GetRequiredService<SettingsStore>(),
            app.Services.GetRequiredService<ScannerSettingsGate>(),
            probe,
            app.Services.GetRequiredService<IDbContextFactory<KennyDb>>(),
            app.Services.GetRequiredService<IOptionsMonitor<KennyOptions>>());

        var result = await settings.SaveAsync("192.0.2.12", "", false, "Existing", "Existing", settings.Snapshot, TestUser.Username, Ct);

        Assert.Equal(ProbeFailure.Unreachable, result.ProbeFailure);
        Assert.Equal("http://192.0.2.11", Assert.Single(settings.Scanners).Url);
    }

    [Fact]
    public async Task A_non_scanner_response_does_not_replace_a_saved_configuration()
    {
        await using var fake = new FakeScannerFactory(new Dictionary<string, string?> { ["Platen"] = "false", ["Adf"] = "false" });
        await using var app = new KennyWebFactory(new Dictionary<string, string?>
        {
            ["Kenny:Scanners:0:Name"] = "Existing",
            ["Kenny:Scanners:0:Url"] = "http://192.0.2.11",
        }, fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();

        var result = await settings.SaveAsync("192.0.2.12", "", false, "Existing", "Existing", settings.Snapshot, TestUser.Username, Ct);

        Assert.Equal(ProbeFailure.InvalidResponse, result.ProbeFailure);
        Assert.Equal("http://192.0.2.11", Assert.Single(settings.Scanners).Url);
    }

    [Fact]
    public async Task An_unfinished_capture_blocks_changes_and_removal_until_it_is_discarded()
    {
        await using var kenny = await new JobHarness().StartAsync();
        var settings = kenny.GetRequired<ScannerSettings>();
        var job = await kenny.StartJobAsync();
        await kenny.WaitForScanAsync(job);
        var snapshot = settings.Snapshot;

        Assert.Equal(ScannerSettingsProblem.InUse, (await settings.RemoveAsync(JobHarness.ScannerName, snapshot, "tester", Ct)).Problem);
        Assert.Equal(ScannerSettingsProblem.InUse, (await settings.SaveAsync("192.0.2.10", "", false, "Renamed", JobHarness.ScannerName, snapshot, "tester", Ct)).Problem);
        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.CancelAsync(job, Ct));
        await using (var db = kenny.Database())
        {
            var account = await db.Accounts.SingleAsync(a => a.NormalizedUsername == "TESTER", Ct);
            account.LastScanner = "fake";
            await db.SaveChangesAsync(Ct);
        }
        Assert.True((await settings.SaveAsync("192.0.2.10", "", false, "Renamed", JobHarness.ScannerName, snapshot, "tester", Ct)).Succeeded);
        Assert.Equal("Renamed", (await kenny.Store.LastCaptureAsync("tester", Ct))?.Scanner);
    }

    [Fact]
    public async Task A_capture_with_a_differently_cased_scanner_name_still_blocks_removal()
    {
        await using var kenny = await new JobHarness().StartAsync();
        await kenny.Store.AddAsync(new Job
        {
            Id = JobFolders.NewId(),
            User = "tester",
            Scanner = "fake",
            Preset = JobHarness.PageByPage,
            State = JobState.Scanning,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);
        var settings = kenny.GetRequired<ScannerSettings>();

        var result = await settings.RemoveAsync(JobHarness.ScannerName, settings.Snapshot, "tester", Ct);

        Assert.Equal(ScannerSettingsProblem.InUse, result.Problem);
    }

    [Fact]
    public async Task Concurrent_edits_from_one_snapshot_do_not_overwrite_each_other()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();
        var snapshot = settings.Snapshot;

        var results = await Task.WhenAll(
            settings.SaveAsync("192.0.2.10", "", false, "First", null, snapshot, TestUser.Username, Ct),
            settings.SaveAsync("192.0.2.11", "", false, "Second", null, snapshot, TestUser.Username, Ct));

        Assert.Single(results, r => r.Succeeded);
        Assert.Single(results, r => r.Problem == ScannerSettingsProblem.Changed);
        Assert.Single(settings.Scanners);
    }

    [Fact]
    public async Task A_list_changed_and_restored_still_rejects_an_old_snapshot()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();
        Assert.True((await settings.SaveAsync("192.0.2.10", "", false, "First", null, settings.Snapshot, TestUser.Username, Ct)).Succeeded);
        var old = settings.Snapshot;
        Assert.True((await settings.SaveAsync("192.0.2.11", "", false, "Second", null, settings.Snapshot, TestUser.Username, Ct)).Succeeded);
        Assert.True((await settings.RemoveAsync("Second", settings.Snapshot, TestUser.Username, Ct)).Succeeded);

        var result = await settings.RemoveAsync("First", old, TestUser.Username, Ct);

        Assert.Equal(ScannerSettingsProblem.Changed, result.Problem);
        Assert.Single(settings.Scanners);
    }

    [Fact]
    public async Task A_new_capture_and_a_removal_cannot_both_succeed()
    {
        await using var kenny = await new JobHarness().StartAsync();
        var settings = kenny.GetRequired<ScannerSettings>();
        var start = kenny.Runner.StartAsync("tester", JobHarness.ScannerName, JobHarness.PageByPage, Ct);
        var remove = settings.RemoveAsync(JobHarness.ScannerName, settings.Snapshot, "tester", Ct);

        var started = await start;
        var removed = await remove;

        if (started.Result == JobCommandResult.Accepted)
        {
            Assert.Equal(ScannerSettingsProblem.InUse, removed.Problem);
            Assert.NotNull(started.JobId);
            await kenny.Runner.CancelAsync(started.JobId, Ct);
        }
        else
        {
            Assert.Equal(JobCommandResult.UnknownScanner, started.Result);
            Assert.True(removed.Succeeded);
        }
    }

    [Fact]
    public async Task The_settings_form_requires_a_current_probe_and_saves_the_detected_scanner()
    {
        await using var fake = new FakeScannerFactory();
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), fake);
        var settings = app.Services.GetRequiredService<ScannerSettings>();
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(settings);
        context.AddAuthorization().SetAuthorized("tester");
        var page = context.Render<ScannerSettingsPage>();
        Assert.True(page.Find("button[type=submit]").HasAttribute("disabled"));

        page.Find("#scanner-address").Change("192.0.2.10");
        await page.FindAll("button").Single(b => b.TextContent == "Check scanner").ClickAsync();
        Assert.False(page.Find("button[type=submit]").HasAttribute("disabled"));
        Assert.NotEmpty(page.Find("#scanner-name").GetAttribute("value") ?? "");

        page.Find("#scanner-address").Change("192.0.2.11");
        Assert.True(page.Find("button[type=submit]").HasAttribute("disabled"));
        await page.FindAll("button").Single(b => b.TextContent == "Check scanner").ClickAsync();
        await page.Find("form").SubmitAsync();

        Assert.Single(settings.Scanners);
        Assert.Contains("Scanner settings saved.", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_in_users_can_open_scanner_settings()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        using var client = app.CreateClient();

        var html = await client.GetStringAsync(new Uri("/settings/scanners", UriKind.Relative), Ct);

        Assert.Contains("IP address", html, StringComparison.Ordinal);
        Assert.Contains("Check scanner", html, StringComparison.Ordinal);
    }

    sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Synthetic connection failure.");
    }
}
