using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bunit;
using Kenny.Core.Access;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Transfer;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components.Pages.Settings;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

/// <summary>Export and import over HTTP and on their page. The archive itself is covered by Kenny.Tests.Transfer.</summary>
public sealed partial class ExportImportTests
{
    const string Password = "synthetic-password-1";

    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_administrator_downloads_an_export_and_uploads_it_in_pieces()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var (admin, token) = await SignInAsync(app, client, isAdmin: true);
        var service = app.Services.GetRequiredService<TransferService>();
        await service.StartExportAsync(admin, Ct);
        await service.WaitAsync();
        var export = (await service.GetAsync(admin, Ct))!.Export!;
        var url = new Uri($"/transfer/exports/{export.Id}", UriKind.Relative);

        // Maintenance is not held up by a download, and a broken one continues where it stopped.
        byte[] first, rest;
        using (var maintenance = app.Services.GetRequiredService<OperationGate>().TryBeginMaintenance())
        {
            Assert.NotNull(maintenance);
            using var whole = await client.GetAsync(url, Ct);
            Assert.Equal(export.FileName, whole.Content.Headers.ContentDisposition?.FileNameStar);
            Assert.True(whole.Headers.CacheControl?.NoStore);
            first = (await whole.Content.ReadAsByteArrayAsync(Ct))[..100];
            using var range = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(100, null) } };
            range.Headers.IfRange = new RangeConditionHeaderValue(whole.Headers.ETag!);
            using var partial = await client.SendAsync(range, Ct);
            Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
            rest = await partial.Content.ReadAsByteArrayAsync(Ct);
        }
        byte[] archive = [.. first, .. rest];
        Assert.Equal(export.Bytes, archive.Length);

        client.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        var state = await BeginAsync(client, archive.Length);
        Assert.Equal(16 * 1024 * 1024, state["pieceBytes"]!.GetValue<int>());
        Assert.Equal(100, (await SendAsync(client, state, 0, first))["received"]!.GetValue<long>());
        Assert.Equal(100, (await BeginAsync(client, archive.Length))["received"]!.GetValue<long>());
        Assert.Equal(archive.Length, (await SendAsync(client, state, 100, rest))["received"]!.GetValue<long>());
        await service.WaitAsync();
        Assert.Empty((await service.GetAsync(admin, Ct))!.Summary!.Blockers);
    }

    [Fact]
    public async Task Pieces_without_a_valid_token_are_refused()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await SignInAsync(app, client, isAdmin: true);

        using var begin = await client.PostAsJsonAsync(new Uri("/transfer/uploads", UriKind.Relative), new { fileName = "a.zip", bytes = 10, lastModified = 1 }, Ct);
        using var content = new ByteArrayContent([1]);
        using var piece = await client.PutAsync(new Uri($"/transfer/uploads/{Guid.NewGuid()}?offset=0", UriKind.Relative), content, Ct);

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (begin.StatusCode, piece.StatusCode));
    }

    [Fact]
    public async Task Members_and_strangers_reach_neither_the_page_nor_the_files()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(), signedIn: false);
        using var member = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var stranger = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var (_, token) = await SignInAsync(app, member, isAdmin: false);
        member.DefaultRequestHeaders.Add("RequestVerificationToken", token);

        foreach (var client in new[] { member, stranger })
        {
            foreach (var path in new[] { "/settings/export-import", $"/transfer/exports/{Guid.NewGuid()}" })
            {
                using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Contains("/sign-in", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
            }
            using var upload = await client.PostAsJsonAsync(new Uri("/transfer/uploads", UriKind.Relative), new { fileName = "a.zip", bytes = 10, lastModified = 1 }, Ct);
            Assert.False(upload.IsSuccessStatusCode);
        }
        var admin = (await app.Services.GetRequiredService<AccountService>().CreateAsync("admin", null, Password, true, null, Ct)).Account!;
        Assert.Null((await app.Services.GetRequiredService<TransferService>().GetAsync(admin, Ct))!.Upload);
        Assert.DoesNotContain("settings/export-import", await member.GetStringAsync(new Uri("/settings", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_leads_from_the_export_to_the_restored_instance()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var admin = (await app.Services.GetRequiredService<AccountService>().CreateAsync("admin", null, Password, true, null, Ct)).Account!;
        var service = app.Services.GetRequiredService<TransferService>();
        using var context = Context(app);
        var page = Render(context, admin);
        Assert.Contains("is not encrypted", page.Markup, StringComparison.Ordinal);

        await page.Find("[data-export-start]").ClickAsync();
        await service.WaitAsync();
        page = Render(context, admin);
        var link = page.WaitForElement("[data-export-ready] a").GetAttribute("href");
        var export = (await service.GetAsync(admin, Ct))!.Export!;
        Assert.Equal($"transfer/exports/{export.Id}", link);

        var path = (await service.OpenExportAsync(admin, export.Id, Ct))!.Value.Path;
        var upload = (await service.BeginUploadAsync(admin, "mine.zip", export.Bytes, 1, Ct)).Upload!;
        page = Render(context, admin);
        page.WaitForAssertion(() => Assert.Contains("The upload of mine.zip is not complete", page.Markup, StringComparison.Ordinal));
        await using (var file = File.OpenRead(path))
            await service.AppendAsync(admin, upload.Id, 0, file, Ct);
        await service.WaitAsync();

        page = Render(context, admin);
        Assert.Contains("Kenny", page.WaitForElement("[data-archive-summary] dl").TextContent, StringComparison.Ordinal);
        Assert.True(page.Find("[data-restore-start]").HasAttribute("disabled"));
        page.Find("#restore-understood").Change(true);
        await page.Find("[data-restore-start]").ClickAsync();
        await service.WaitAsync();

        page = Render(context, admin);
        Assert.Contains("Everything is restored", page.WaitForElement("[data-restored]").TextContent, StringComparison.Ordinal);
        Assert.Empty(page.FindAll("[data-archive-summary]"));
    }

    /// <summary>Another administrator can replace the upload between the confirmation and the click.</summary>
    [Fact]
    public async Task The_confirmation_counts_only_for_the_archive_it_was_given_for()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var admin = (await app.Services.GetRequiredService<AccountService>().CreateAsync("admin", null, Password, true, null, Ct)).Account!;
        var service = app.Services.GetRequiredService<TransferService>();
        async Task UploadOwnExportAsync(string name)
        {
            await service.StartExportAsync(admin, Ct);
            await service.WaitAsync();
            var export = (await service.GetAsync(admin, Ct))!.Export!;
            var upload = (await service.BeginUploadAsync(admin, name, export.Bytes, 1, Ct)).Upload!;
            await using (var file = File.OpenRead((await service.OpenExportAsync(admin, export.Id, Ct))!.Value.Path))
                await service.AppendAsync(admin, upload.Id, 0, file, Ct);
            await service.WaitAsync();
        }
        await UploadOwnExportAsync("first.zip");
        using var context = Context(app);
        var page = Render(context, admin);
        await page.WaitForElement("#restore-understood").ChangeAsync(new() { Value = true });
        page.WaitForAssertion(() => Assert.True(page.Find("#restore-understood").HasAttribute("checked")));
        Assert.False(page.Find("[data-restore-start]").HasAttribute("disabled"));

        await UploadOwnExportAsync("second.zip");
        page.WaitForAssertion(() => Assert.Contains("second.zip", page.Find("[data-archive-summary]").TextContent, StringComparison.Ordinal), TimeSpan.FromSeconds(20));

        Assert.False(page.Find("#restore-understood").HasAttribute("checked"));
        Assert.True(page.Find("[data-restore-start]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task The_page_says_why_this_instance_cannot_take_an_archive()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var admin = (await app.Services.GetRequiredService<AccountService>().CreateAsync("admin", null, Password, true, null, Ct)).Account!;
        await app.Services.GetRequiredService<JobStore>().AddAsync(new Job { Id = JobFolders.NewId(), User = "admin", Scanner = "s", Preset = "p" }, Ct);
        var service = app.Services.GetRequiredService<TransferService>();
        await service.StartExportAsync(admin, Ct);
        await service.WaitAsync();
        var export = (await service.GetAsync(admin, Ct))!.Export!;
        var upload = (await service.BeginUploadAsync(admin, "mine.zip", export.Bytes, 1, Ct)).Upload!;
        await using (var file = File.OpenRead((await service.OpenExportAsync(admin, export.Id, Ct))!.Value.Path))
            await service.AppendAsync(admin, upload.Id, 0, file, Ct);
        await service.WaitAsync();

        using var context = Context(app);
        var page = Render(context, admin);

        Assert.Contains("also discarded ones: 1", page.WaitForElement("[data-archive-blockers]").TextContent, StringComparison.Ordinal);
        Assert.Empty(page.FindAll("[data-restore-start]"));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void Every_outcome_has_a_text(string language)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            using var context = new BunitContext();
            context.Services.AddKennyLocalization();
            var text = context.Services.GetRequiredService<Messages>();
            var texts = Enum.GetValues<TransferProblem>().Select(p => text.For(new TransferFailure(p, "x")))
                .Concat(Enum.GetValues<TransferPhase>().Select(text.For))
                .Concat(Enum.GetValues<ArchiveWarningKind>().Select(k => text.For(new ArchiveWarning(k, "x", 3))))
                .Concat(Enum.GetValues<RestoreBlockerKind>().Select(k => text.For(new RestoreBlocker(k, 3))))
                .Concat(Enum.GetValues<ProcessingProblem>().Select(text.For));
            Assert.All(texts, t => Assert.DoesNotMatch(@"^\w+\.\w+$|\{\d\}", t));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    static BunitContext Context(KennyWebFactory app)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.AddAuthorization().SetAuthorized("admin");
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(app.Services.GetRequiredService<TransferService>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DateDisplay>());
        context.Services.AddSingleton(TimeProvider.System);
        return context;
    }

    static IRenderedComponent<ExportImportPage> Render(BunitContext context, SignedInUser admin) =>
        context.Render<ExportImportPage>(parameters => parameters.AddCascadingValue(Task.FromResult(new AuthenticationState(KennyClaims.Principal(admin)))));

    static async Task<JsonNode> BeginAsync(HttpClient client, long bytes)
    {
        using var response = await client.PostAsJsonAsync(new Uri("/transfer/uploads", UriKind.Relative), new { fileName = "a.zip", bytes, lastModified = 1 }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    static async Task<JsonNode> SendAsync(HttpClient client, JsonNode state, long offset, byte[] bytes)
    {
        using var content = new ByteArrayContent(bytes);
        using var response = await client.PutAsync(new Uri($"/transfer/uploads/{state["id"]}?offset={offset}", UriKind.Relative), content, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    /// <summary>Signs a new account in and returns it with a token for requests from a script.</summary>
    static async Task<(SignedInUser User, string Token)> SignInAsync(KennyWebFactory app, HttpClient client, bool isAdmin)
    {
        var user = (await app.Services.GetRequiredService<AccountService>().CreateAsync("someone", null, Password, isAdmin, null, Ct)).Account!;
        var address = new Uri("/sign-in", UriKind.Relative);
        var page = await client.GetStringAsync(address, Ct);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(page),
            ["_handler"] = "sign-in",
            ["Form.Username"] = "someone",
            ["Form.Password"] = Password,
        });
        using var response = await client.PostAsync(address, form, Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (user, Token(await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct)));
    }

    static string Token(string html) => WebUtility.HtmlDecode(AntiforgeryField().Match(html).Groups[1].Value);

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryField();
}
