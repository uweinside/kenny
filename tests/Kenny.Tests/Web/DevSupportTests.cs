using System.Net;
using System.Text.Encodings.Web;
using Bunit;
using Bunit.TestDoubles;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.Tests.Data;
using Kenny.Tests.Escl;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components;
using Kenny.Web.Components.Pages;
using Kenny.Web.Components.Pages.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Web;

public sealed class DevSupportTests
{
    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Development_support_is_available_in_settings_to_admins_in_every_environment(string environment)
    {
        await using var scanner = new FakeScannerFactory(new Dictionary<string, string?>());
        var settings = new Dictionary<string, string?>
        {
            ["Kenny:Scanners:0:Name"] = "Test scanner",
            ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
        };
        await using var app = new KennyWebFactory(settings, scanner, environment: environment);
        using var client = app.CreateClient();

        var page = await client.GetStringAsync(new Uri("/settings/dev-support", UriKind.Relative), Ct);
        var settingsPage = await client.GetStringAsync(new Uri("/settings", UriKind.Relative), Ct);
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("<p class=\"muted mt-1\">Development</p>", page, StringComparison.Ordinal);
        Assert.Contains("Import documents", page, StringComparison.Ordinal);
        Assert.Contains("Rerun Kenny OCR and replace metadata with AI", page, StringComparison.Ordinal);
        Assert.Contains("Delete all data except accounts", page, StringComparison.Ordinal);
        Assert.Contains("href=\"settings/dev-support\"", settingsPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Kenny sniffed everywhere", page, StringComparison.Ordinal);
        Assert.DoesNotContain("dev-support", home, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_support_requires_authentication()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), signedIn: false, environment: "Production");
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri("/settings/dev-support", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/sign-in", response.Headers.Location?.PathAndQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_support_refuses_non_admins()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), environment: "Production");
        await using var nonAdmin = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddAuthentication(options => options.DefaultScheme = "NonAdmin")
                .AddScheme<AuthenticationSchemeOptions, NonAdminUser>("NonAdmin", _ => { })));
        using var client = nonAdmin.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri("/settings/dev-support", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var settings = await client.GetAsync(new Uri("/settings", UriKind.Relative), Ct);
        var settingsPage = await settings.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("settings/dev-support", settingsPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Production_reset_keeps_the_web_server_running_and_removes_documents()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var settings = database.Settings.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
        settings["Kenny:Jobs:Folder"] = Path.Combine(folder.Path, "jobs");
        settings["Kenny:Archive:Folder"] = Path.Combine(folder.Path, "archive");
        settings["Kenny:SignIn:KeyFolder"] = Path.Combine(folder.Path, "keys");
        await using var app = new KennyWebFactory(settings, environment: "Production");
        using var client = app.CreateClient();
        var admin = (await app.Services.GetRequiredService<AccountService>()
            .CreateAsync("admin", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var writer = app.Services.GetRequiredService<DocumentWriter>();
        using var original = new MemoryStream("synthetic original"u8.ToArray());
        await writer.FileAsync(new DocumentFiling(new("test", "1", 1), admin.Id, "Synthetic",
            [new(1, 1, [])],
            [new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)])]), Ct);

        Assert.Equal(ResetResult.Completed, await app.Services.GetRequiredService<DevelopmentReset>()
            .ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        using var response = await client.GetAsync(new Uri("/settings/dev-support", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = database.CreateDbContext();
        Assert.Empty(await db.Documents.ToListAsync(Ct));
        Assert.True(await db.Accounts.AnyAsync(account => account.Id == admin.Id, Ct));
        Assert.Empty(Directory.GetFiles(Path.Combine(folder.Path, "archive", "originals")));
    }

    [Fact]
    public async Task Confirming_a_reset_shows_success_and_keeps_the_server_running()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), environment: "Production");
        using var client = app.CreateClient();
        var admin = (await app.Services.GetRequiredService<AccountService>()
            .CreateAsync("admin", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        using var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("admin");
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(app.Services.GetRequiredService<OperationGate>());
        context.Services.AddSingleton(app.Services.GetRequiredService<ResetNotifications>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DevPaperlessImport>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DevelopmentReset>());
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(admin)));
        var page = context.Render<DevSupportPage>(parameters => parameters.AddCascadingValue(authentication));
        using var other = new BunitContext();
        other.AddAuthorization().SetAuthorized("reader");
        other.Services.AddKennyLocalization();
        other.Services.AddSingleton(app.Services.GetRequiredService<OperationGate>());
        other.Services.AddSingleton(app.Services.GetRequiredService<ResetNotifications>());
        other.Services.AddOptions<KennyOptions>();
        other.Services.AddSingleton(TimeProvider.System);
        other.Services.AddSingleton<DateDisplay>();
        other.Services.AddSingleton(BuildInformation.Current);
        var otherPage = other.Render<AboutPage>();
        page.WaitForAssertion(() =>
            Assert.False(page.FindAll("button").Single(button => button.TextContent == "Refresh status").HasAttribute("disabled")));
        await page.InvokeAsync(() => page.Find("#reset-confirmation").ChangeAsync("DELETE DOCUMENTS"));

        await page.InvokeAsync(() => page.FindAll("button")
            .Single(button => button.TextContent.Contains("Delete all data", StringComparison.Ordinal)).ClickAsync());

        page.WaitForAssertion(() => Assert.Contains("Data wiped. Accounts were kept.", page.Markup, StringComparison.Ordinal));
        Assert.False(context.Services.GetRequiredService<ResetCircuit>().IsStale);
        otherPage.WaitForAssertion(() => Assert.True(other.Services.GetRequiredService<ResetCircuit>().IsStale));
        var navigation = (BunitNavigationManager)other.Services.GetRequiredService<NavigationManager>();
        otherPage.WaitForAssertion(() => Assert.True(Assert.Single(navigation.History).Options.ForceLoad));
        using var response = await client.GetAsync(new Uri("/settings/dev-support", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Events_queued_during_a_reset_cannot_apply_stale_component_state()
    {
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        var page = context.Render<ResetCounter>();
        var gate = context.Services.GetRequiredService<OperationGate>();
        using var maintenance = gate.TryBeginMaintenance();
        Assert.NotNull(maintenance);
        var click = page.Find("button").ClickAsync();
        Assert.False(click.IsCompleted);

        context.Services.GetRequiredService<ResetNotifications>().NotifyCompleted(null);
        maintenance.Dispose();
        await click;

        Assert.Equal(0, page.Instance.Count);
    }

    public sealed class ResetCounter : OperationComponentBase
    {
        public int Count { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "onclick", EventCallback.Factory.Create(this, () => Count++));
            builder.CloseElement();
        }
    }

    [Fact]
    public async Task Garbage_collection_is_an_admin_setting_that_shows_counts_and_needs_the_typed_confirmation()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), environment: "Production");
        using (var client = app.CreateClient())
        {
            var settingsPage = await client.GetStringAsync(new Uri("/settings", UriKind.Relative), Ct);
            Assert.Contains("href=\"settings/garbage-collection\"", settingsPage, StringComparison.Ordinal);
            using var route = await client.GetAsync(new Uri("/settings/garbage-collection", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, route.StatusCode);
        }
        await using (var nonAdmin = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddAuthentication(options => options.DefaultScheme = "NonAdmin")
                .AddScheme<AuthenticationSchemeOptions, NonAdminUser>("NonAdmin", _ => { }))))
        {
            using var client = nonAdmin.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var refused = await client.GetAsync(new Uri("/settings/garbage-collection", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var settingsPage = await client.GetStringAsync(new Uri("/settings", UriKind.Relative), Ct);
            Assert.DoesNotContain("settings/garbage-collection", settingsPage, StringComparison.Ordinal);
        }

        var admin = (await app.Services.GetRequiredService<AccountService>()
            .CreateAsync("admin", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var writer = app.Services.GetRequiredService<DocumentWriter>();
        using var original = new MemoryStream("synthetic original"u8.ToArray());
        var document = await writer.FileAsync(new DocumentFiling(new("test", "1", 1), admin.Id, "Synthetic secret title",
            [new(1, 1, [])],
            [new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)])]), Ct);
        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            await db.Documents.Where(d => d.Id == document)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.TrashedAt, DateTimeOffset.UtcNow), Ct);
        }
        using var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("admin");
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(app.Services.GetRequiredService<OperationGate>());
        context.Services.AddSingleton(app.Services.GetRequiredService<ResetNotifications>());
        context.Services.AddSingleton(app.Services.GetRequiredService<TrashCollector>());
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(admin)));
        var page = context.Render<GarbageCollectionPage>(parameters => parameters.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.Contains("Documents in the trash: 1", page.Find("[data-garbage-counts]").TextContent,
            StringComparison.Ordinal));
        Assert.DoesNotContain("Synthetic secret title", page.Markup, StringComparison.Ordinal);
        Assert.True(page.Find("[data-garbage-run]").HasAttribute("disabled"));
        page.Find("#garbage-confirmation").Input("empty trash");
        Assert.True(page.Find("[data-garbage-run]").HasAttribute("disabled"));
        page.Find("#garbage-confirmation").Input(TrashCollector.Confirmation);

        await page.Find("[data-garbage-run]").ClickAsync();

        page.WaitForAssertion(() => Assert.Contains("Removed permanently. Documents: 1", page.Find("[data-garbage-result]").TextContent,
            StringComparison.Ordinal));
        Assert.Contains("There is nothing to remove.", page.Markup, StringComparison.Ordinal);
        await using var after = await databases.CreateDbContextAsync(Ct);
        Assert.Empty(await after.Documents.ToListAsync(Ct));
    }

    sealed class NonAdminUser(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principal = KennyClaims.Principal(new SignedInUser(42, "tester", "Test User", IsAdmin: false, SecurityStamp: "test"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "NonAdmin")));
        }
    }
}
