using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Bunit;
using ImageMagick;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Tags;
using Kenny.Tests.Escl;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components.Pages;
using Kenny.Web.Components.Review;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Web;

public sealed partial class JobFlowTests
{
    static readonly Dictionary<string, string?> Settings = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
        ["Kenny:Scanners:0:Name"] = "Test scanner",
        ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
    };

    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task Review_save_shortcut_commits_pending_tag_without_accepting()
    {
        await using var app = new KennyWebFactory(Settings);
        var id = await SeedJobAsync(app, JobState.Review, new ReviewDraft { Title = "Synthetic title" });
        var drafts = app.Services.GetRequiredService<ReviewDrafts>();
        var store = app.Services.GetRequiredService<JobStore>();
        using var context = new BunitContext();
        var page = RenderReviewPage(context, app, id);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#tag")));

        await page.Find("#tag").InputAsync("Synthetic tag");
        var queue = page.FindComponent<ReviewQueueBar>();
        await queue.InvokeAsync(() => queue.Instance.Shortcut("save"));

        var opened = await drafts.OpenAsync(id, Ct);
        Assert.Contains("Synthetic tag", opened.Draft?.Tags ?? []);
        Assert.Equal(JobState.Review, (await store.GetAsync(id, Ct))?.State);
    }

    [Fact]
    public async Task Review_actions_keep_their_confirmations_and_can_be_cancelled()
    {
        await using var app = new KennyWebFactory(Settings);
        var id = await SeedJobAsync(app, JobState.Review, new ReviewDraft { Title = "Synthetic title" });
        using var context = new BunitContext();
        var page = RenderReviewPage(context, app, id);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#tag")));

        page.FindAll("button").Single(button => button.TextContent.Trim() == "Analyse again").Click();
        page.WaitForAssertion(() => Assert.Contains("Ask Mistral again?", page.Markup, StringComparison.Ordinal));
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Keep").Click();
        page.WaitForAssertion(() => Assert.DoesNotContain("Ask Mistral again?", page.Markup, StringComparison.Ordinal));

        page.FindAll("button").Single(button => button.TextContent.Trim() == "Discard job").Click();
        page.WaitForAssertion(() => Assert.Contains("Discard this job and its scan?", page.Markup, StringComparison.Ordinal));
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Keep").Click();
        page.WaitForAssertion(() => Assert.DoesNotContain("Discard this job and its scan?", page.Markup, StringComparison.Ordinal));
        Assert.Equal(JobState.Review, (await app.Services.GetRequiredService<JobStore>().GetAsync(id, Ct))?.State);
    }

    [Fact]
    public async Task A_failed_tagging_is_shown_and_repeating_it_fills_the_draft_but_never_restores_a_removed_tag()
    {
        using var mistral = new MistralMock();
        using var key = new TempFolder();
        var keyFile = Path.Combine(key.Path, "mistral_key");
        await File.WriteAllTextAsync(keyFile, "test-key", Ct);
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(Settings)
        {
            ["Kenny:Mistral:Url"] = mistral.Url,
            ["Kenny:Mistral:KeyFile"] = keyFile,
        });
        // Without an account the job's owner has no tags to be offered.
        await app.Services.GetRequiredService<AccountService>()
            .CreateAsync(TestUser.Username, null, "Synthetic account passphrase", false, null, Ct);
        await app.Services.GetRequiredService<TagStore>().SaveAsync(new TagDraft(null, null,
            new TagDefinition("Familie Muster") { Subjects = [new TagSubject("Erika Muster", [])] }), Ct);
        var id = await SeedJobAsync(app, JobState.Review);
        var folders = app.Services.GetRequiredService<JobFolders>();
        await folders.WriteTextAsync(id, JobFolders.AiReply, MistralMock.ValidReply, Ct);
        await folders.WriteTextAsync(id, JobFolders.TesseractText, "Rechnung an Erika Muster", Ct);
        var store = app.Services.GetRequiredService<JobStore>();
        await store.UpdateAsync(id, job => job.TagProblem = AnalysisProblem.DailyLimit, Ct);
        var answer = MistralMock.ChatAnswer(
            """{"tags":[{"name":"Familie Muster","tag":"Familie Muster","urteil":"ja","grund":"Empfängerin.","beleg":"Erika Muster"}]}""");
        mistral.Chat((200, answer), (200, answer));
        var drafts = app.Services.GetRequiredService<ReviewDrafts>();
        var runner = app.Services.GetRequiredService<JobRunner>();
        using var context = new BunitContext();
        var page = RenderReviewPage(context, app, id);
        var wait = TimeSpan.FromSeconds(20);
        page.WaitForAssertion(() => Assert.Contains("Tags could not be checked.", page.Find("[data-tag-status]").TextContent, StringComparison.Ordinal), wait);

        page.Find("#suggest-tags").Click();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Remove Familie Muster", page.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("could not be checked", page.Find("[data-tag-status]").TextContent, StringComparison.Ordinal);
            Assert.Contains("✓ Saved", page.Markup, StringComparison.Ordinal);
        }, wait);
        Assert.Contains("Familie Muster", (await drafts.GetAsync(id, Ct))!.Tags);

        page.Find("button[aria-label='Remove Familie Muster']").Click();
        page.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("Remove Familie Muster", page.Markup, StringComparison.Ordinal);
            Assert.Contains("✓ Saved", page.Markup, StringComparison.Ordinal);
        }, wait);
        page.Find("#suggest-tags").Click();
        page.WaitForAssertion(() =>
        {
            Assert.Equal(2, mistral.ChatRequests.Count);
            Assert.False(runner.IsTagging(id));
            Assert.NotNull(page.Find("#suggest-tags"));
        }, wait);

        var draft = await drafts.GetAsync(id, Ct);
        Assert.DoesNotContain("Familie Muster", draft!.Tags);
        Assert.Equal(["Familie Muster"], draft.RejectedTags);
    }

    static IRenderedComponent<JobPage> RenderReviewPage(BunitContext context, KennyWebFactory app, string id)
    {
        context.Services.AddKennyLocalization();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(app.Services.GetRequiredService<JobStore>());
        context.Services.AddSingleton(app.Services.GetRequiredService<JobRunner>());
        context.Services.AddSingleton(app.Services.GetRequiredService<JobFolders>());
        context.Services.AddSingleton(app.Services.GetRequiredService<JobEvents>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DocumentReader>());
        context.Services.AddSingleton(app.Services.GetRequiredService<ReviewDrafts>());
        context.Services.AddSingleton(app.Services.GetRequiredService<ReviewNavigator>());
        context.Services.AddSingleton(app.Services.GetRequiredService<JobProcessor>());
        context.Services.AddSingleton(app.Services.GetRequiredService<IOptions<KennyOptions>>());
        context.Services.AddSingleton(app.Services.GetRequiredService<DateDisplay>());
        var caller = new SignedInUser(42, TestUser.Username, "Test User", true, "test");
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        return context.Render<JobPage>(p => p.Add(c => c.Id, id).AddCascadingValue(authentication));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Done_job_shows_the_archive_identifier_only_when_visible(bool trash)
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var id = JobFolders.NewId();
        var documentId = Guid.NewGuid();
        await app.Services.GetRequiredService<JobStore>().AddAsync(new Job
        {
            Id = id,
            User = TestUser.Username,
            Scanner = "Test scanner",
            Preset = "page-by-page",
            State = JobState.Done,
            DocumentId = documentId,
            ReviewedBy = TestUser.Username,
            Reviewed = DateTimeOffset.UtcNow,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);

        var databases = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            db.Accounts.Add(new Account
            {
                Id = 42,
                Username = TestUser.Username,
                NormalizedUsername = "TESTER",
                DisplayName = "Test User",
                IsAdmin = true,
                SecurityStamp = "test",
            });
            db.Accounts.Add(new Account
            {
                Id = 43,
                Username = "other",
                NormalizedUsername = "OTHER",
                DisplayName = "Other",
                SecurityStamp = "other",
            });
            db.Documents.Add(new Document
            {
                Id = documentId,
                OwnerId = 42,
                Source = "scan",
                SourceItemId = id,
                Title = "Synthetic filed scan",
            });
            await db.SaveChangesAsync(Ct);
        }

        var html = await client.GetStringAsync(new Uri($"/jobs/{id}", UriKind.Relative), Ct);

        Assert.Contains("Archive document", html, StringComparison.Ordinal);
        Assert.Contains(documentId.ToString(), html, StringComparison.Ordinal);
        Assert.DoesNotContain($"/documents/{documentId}", html, StringComparison.Ordinal);

        await using (var db = await databases.CreateDbContextAsync(Ct))
        {
            var document = db.Documents.Where(d => d.Id == documentId);
            if (trash)
                await document.ExecuteUpdateAsync(set => set.SetProperty(d => d.TrashedAt, DateTimeOffset.UtcNow), Ct);
            else
                await document.ExecuteUpdateAsync(set => set.SetProperty(d => d.OwnerId, 43), Ct);
        }
        var unavailable = await client.GetStringAsync(new Uri($"/jobs/{id}", UriKind.Relative), Ct);

        Assert.Contains("The archived document is not available to you.", unavailable, StringComparison.Ordinal);
        Assert.DoesNotContain(documentId.ToString(), unavailable, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic filed scan", unavailable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scan_button_starts_a_job_whose_page_is_served_as_an_image()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var token = AntiforgeryField().Match(home).Groups[1].Value;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token),
            ["scanner"] = "Test scanner",
            ["preset"] = "page-by-page",
        });
        using var started = await client.PostAsync(new Uri("/jobs", UriKind.Relative), form, Ct);

        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        var jobPage = started.Headers.Location?.OriginalString ?? "";
        Assert.Matches("^/jobs/[0-9a-f]{32}$", jobPage);
        var job = await app.Services.GetRequiredService<JobStore>().GetAsync(jobPage["/jobs/".Length..], Ct);
        Assert.Equal(TestUser.Username, job?.User);

        using var image = await WaitForPageAsync(client, jobPage + "/pages/1");
        Assert.Equal("image/jpeg", image.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", image.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Duplex_shows_saved_pages_and_a_repeat_action_and_remembers_the_selection()
    {
        await using var scanner = new FakeScannerFactory(new Dictionary<string, string?> { ["PageDelayMs"] = "60000", ["PagesInFeeder"] = "1" });
        await using var app = new KennyWebFactory(new Dictionary<string, string?>(Settings) { ["Kenny:Mistral:DailyLimitUsd"] = "0" }, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var accounts = app.Services.GetRequiredService<AccountService>();
        Assert.True((await accounts.CreateAsync(TestUser.Username, null, "Synthetic account passphrase", true, null, Ct)).Succeeded);
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("Choose a scanner and preset", home, StringComparison.Ordinal);
        var path = await PostScanAsync(client, home);
        await scanner.ReleasePageAsync(Ct);

        var live = await WaitForMarkupAsync(client, path, "1 page saved so far.");
        Assert.Contains("Latest page", live, StringComparison.Ordinal);
        Assert.DoesNotContain("Scan next document", live, StringComparison.Ordinal);
        await scanner.ReleasePageAsync(Ct);

        var saved = await WaitForMarkupAsync(client, path, "Capture saved: 2 pages.");
        Assert.Contains("Scan next document", saved, StringComparison.Ordinal);
        Assert.Contains($"{path.TrimStart('/')}/thumbnails/1", saved, StringComparison.Ordinal);
        using var thumbnail = await client.GetAsync(new Uri(path + "/thumbnails/1", UriKind.Relative), Ct);
        thumbnail.EnsureSuccessStatusCode();
        Assert.True(thumbnail.Headers.CacheControl?.NoStore);
        using var image = new MagickImage(await thumbnail.Content.ReadAsByteArrayAsync(Ct));
        Assert.InRange(image.Width, 1u, 240u);
        Assert.InRange(image.Height, 1u, 320u);

        using var anotherBrowser = app.CreateClient();
        var remembered = await anotherBrowser.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var quickAction = remembered.IndexOf("Scan from feeder", StringComparison.Ordinal);
        var options = remembered.IndexOf("Scan options", StringComparison.Ordinal);
        Assert.True(quickAction >= 0 && options > quickAction);
        var store = app.Services.GetRequiredService<JobStore>();
        Assert.Equal(new CaptureSelection("Test scanner", "duplex"), await store.LastCaptureAsync(TestUser.Username, Ct));
        Assert.Null(await store.LastCaptureAsync("someone-else", Ct));
        Assert.NotEqual(path, await PostScanAsync(client, saved));
    }

    [Fact]
    public async Task Review_page_shows_the_draft_for_editing_without_asking_paperless()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var id = JobFolders.NewId();
        var folders = app.Services.GetRequiredService<JobFolders>();
        folders.Create(id);
        await folders.WriteTextAsync(id, JobFolders.TesseractText, "Synthetischer Text", Ct);
        await folders.WriteTextAsync(id, JobFolders.AiReply,
            """{"titel":"Rechnung Musterfirma","datum":"2024-03-01","datumsbeleg":"vom 01.03.2024","korrespondent":"Musterfirma GmbH","partnerbeleg":"Musterfirma GmbH","typ":"Rechnung","typbeleg":"Rechnung","tags":[],"felder":[],"kurz":"Rechnung der Musterfirma.","unsicher":"","nicht_vorhanden":[],"entscheidung":""}""",
            Ct);
        await app.Services.GetRequiredService<JobStore>().AddAsync(new Job
        {
            Id = id,
            User = "tester",
            Scanner = "Test scanner",
            Preset = "page-by-page",
            State = JobState.Review,
            Pages = 1,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);
        await app.Services.GetRequiredService<ReviewDrafts>().SaveAsync(
            id,
            new ReviewDraft { Title = "Rechnung Stuhl", Date = "01.03.2024", Tags = { "Versicherung" } },
            Ct);

        var html = await client.GetStringAsync(new Uri($"/jobs/{id}", UriKind.Relative), Ct);

        Assert.Contains("value=\"Rechnung Stuhl\"", html, StringComparison.Ordinal);
        Assert.Contains("Versicherung", html, StringComparison.Ordinal);
        Assert.Contains(">Accept</button>", html, StringComparison.Ordinal);
        Assert.Contains("✓ Saved.", html, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"#date\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"date-error\"", html, StringComparison.Ordinal);
        Assert.Contains("Checks held back:", html, StringComparison.Ordinal);
        Assert.Contains("2024-03-01", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Held back by the checks", html, StringComparison.Ordinal);
        // The review no longer reads Paperless's catalog (decision 24), so a missing token is not its concern.
        Assert.DoesNotContain("No Paperless API token", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_shows_its_place_in_the_queue_with_keyboard_accept_and_next_skip_and_recovery()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var first = await SeedJobAsync(app, JobState.Review, new ReviewDraft { Title = "Erste", Date = "2024-03-01" });
        var second = await SeedJobAsync(app, JobState.Review, new ReviewDraft { Title = "Zweite", Date = "2024-03-02" });
        await SeedJobAsync(app, JobState.Failed);

        var html = await client.GetStringAsync(new Uri($"/jobs/{first}", UriKind.Relative), Ct);

        Assert.Contains("aria-label=\"Review queue\"", html, StringComparison.Ordinal);
        Assert.Contains("Review 1 of 2", html, StringComparison.Ordinal);
        Assert.Contains(">Accept &amp; next</button>", html, StringComparison.Ordinal);
        // Blazor encodes the plus sign in attributes.
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Contains("aria-keyshortcuts=\"Control+Enter\"", decoded, StringComparison.Ordinal);
        Assert.Contains("aria-keyshortcuts=\"Alt+N\"", decoded, StringComparison.Ordinal);
        Assert.Contains("Skip", html, StringComparison.Ordinal);
        Assert.Contains("1 job needs recovery", html, StringComparison.Ordinal);
        Assert.Contains("href=\"inbox/needs-you\"", html, StringComparison.Ordinal);
        // Opening a review never accepts it or the one after it.
        var store = app.Services.GetRequiredService<JobStore>();
        Assert.Equal(JobState.Review, (await store.GetAsync(first, Ct))?.State);
        Assert.Equal(JobState.Review, (await store.GetAsync(second, Ct))?.State);
    }

    [Fact]
    public async Task Accepted_job_offers_the_next_waiting_review()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var done = await SeedJobAsync(app, JobState.Done);
        var waiting = await SeedJobAsync(app, JobState.Review, new ReviewDraft { Title = "Wartet", Date = "2024-03-01" });

        var html = await client.GetStringAsync(new Uri($"/jobs/{done}", UriKind.Relative), Ct);

        Assert.Contains("1 ready for review", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"jobs/{waiting}\"", html, StringComparison.Ordinal);
        Assert.Contains("Review next", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "kenny-sleep")]
    [InlineData(ProcessingStep.Waiting, "kenny-sleep")]
    [InlineData(ProcessingStep.Enhancing, "kenny-128")]
    [InlineData(ProcessingStep.MistralOcr, "kenny-ai")]
    [InlineData(ProcessingStep.Analysing, "kenny-ai")]
    public async Task Processing_job_shows_kenny_doing_the_current_step(ProcessingStep? step, string drawing)
    {
        await using var app = new KennyWebFactory(Settings);
        using var client = app.CreateClient();
        var id = await SeedJobAsync(app, JobState.Processing);
        await app.Services.GetRequiredService<JobStore>().UpdateAsync(id, job => job.Step = step, Ct);

        var html = await client.GetStringAsync(new Uri($"/jobs/{id}", UriKind.Relative), Ct);

        var document = await new HtmlParser().ParseDocumentAsync(html, Ct);
        Assert.Contains(drawing == "kenny-sleep" ? "Kenny is napping" : "Kenny is on it", document.Body?.TextContent, StringComparison.Ordinal);
        var source = Assert.Single(document.QuerySelectorAll("main .card img")).GetAttribute("src");
        Assert.StartsWith($"img/{drawing}.", source, StringComparison.Ordinal);
        using var image = await client.GetAsync(new Uri("/" + source, UriKind.Relative), Ct);
        Assert.Equal("image/webp", image.Content.Headers.ContentType?.MediaType);
    }

    static async Task<string> SeedJobAsync(KennyWebFactory app, JobState state, ReviewDraft? draft = null)
    {
        var id = JobFolders.NewId();
        app.Services.GetRequiredService<JobFolders>().Create(id);
        await app.Services.GetRequiredService<JobStore>().AddAsync(new Job
        {
            Id = id,
            User = "tester",
            Scanner = "Test scanner",
            Preset = "page-by-page",
            State = state,
            Pages = 1,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);
        if (draft is not null)
            await app.Services.GetRequiredService<ReviewDrafts>().SaveAsync(id, draft, Ct);
        return id;
    }

    [Fact]
    public async Task Review_shows_the_document_with_its_pages_and_texts_beside_the_form()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var id = JobFolders.NewId();
        var folders = app.Services.GetRequiredService<JobFolders>();
        folders.Create(id);
        await folders.WriteTextAsync(id, JobFolders.PagesJson,
            """[{"Number":1,"SkewAngle":0,"Deskewed":false,"DarkShare":0.04,"Blank":false},{"Number":2,"SkewAngle":1.5,"Deskewed":true,"DarkShare":0.03,"Blank":false}]""", Ct);
        await folders.WritePageAsync(id, 1, [1], "image/jpeg", Ct);
        await folders.WritePageAsync(id, 2, [2], "image/jpeg", Ct);
        await folders.WriteTextAsync(id, JobFolders.TesseractText, "Synthetischer Text", Ct);
        await app.Services.GetRequiredService<JobStore>().AddAsync(new Job
        {
            Id = id,
            User = "tester",
            Scanner = "Test scanner",
            Preset = "page-by-page",
            State = JobState.Review,
            Pages = 2,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);

        var html = await client.GetStringAsync(new Uri($"/jobs/{id}", UriKind.Relative), Ct);

        Assert.Contains("aria-label=\"Document\"", html, StringComparison.Ordinal);
        Assert.Contains("Page 1 of 2", html, StringComparison.Ordinal);
        Assert.Contains($"jobs/{id}/enhanced/2", html, StringComparison.Ordinal);
        Assert.Contains(">Tesseract text", html, StringComparison.Ordinal);
        // Without Mistral's text or an AI proposal, their tabs are left out rather than shown empty.
        Assert.DoesNotContain(">Mistral text", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">AI checks", html, StringComparison.Ordinal);
        Assert.Contains(">Accept</button>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Job_start_without_antiforgery_token_is_refused()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["scanner"] = "Test scanner", ["preset"] = "page-by-page" });

        using var response = await client.PostAsync(new Uri("/jobs", UriKind.Relative), form, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_scanner_returns_to_the_home_page_with_the_problem()
    {
        await using var scanner = new FakeScannerFactory();
        await using var app = new KennyWebFactory(Settings, scanner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(AntiforgeryField().Match(home).Groups[1].Value),
            ["scanner"] = "Gone scanner",
            ["preset"] = "page-by-page",
        });

        using var response = await client.PostAsync(new Uri("/jobs", UriKind.Relative), form, Ct);

        Assert.Equal("/?problem=UnknownScanner", response.Headers.Location?.OriginalString);
        var html = await client.GetStringAsync(response.Headers.Location, Ct);
        Assert.Contains("This scanner is no longer configured.", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/jobs/not-a-job/pages/1")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef/pages/1")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef/enhanced/1")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef/thumbnails/1")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef/document.pdf")]
    [InlineData("/jobs/..%2F..%2Fetc/document.pdf")]
    public async Task Page_image_of_an_unknown_job_is_not_found(string path)
    {
        await using var app = new KennyWebFactory(Settings);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    static async Task<HttpResponseMessage> WaitForPageAsync(HttpClient client, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            if (response.StatusCode == HttpStatusCode.OK || DateTime.UtcNow > deadline)
                return response;
            response.Dispose();
            await Task.Delay(50, Ct);
        }
    }

    static async Task<string> PostScanAsync(HttpClient client, string html)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(AntiforgeryField().Match(html).Groups[1].Value),
            ["scanner"] = "Test scanner",
            ["preset"] = "duplex",
        });
        using var response = await client.PostAsync(new Uri("/jobs", UriKind.Relative), form, Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var path = response.Headers.Location?.OriginalString ?? "";
        Assert.Matches("^/jobs/[0-9a-f]{32}$", path);
        return path;
    }

    static async Task<string> WaitForMarkupAsync(HttpClient client, string path, string text)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string html;
        do
        {
            html = await client.GetStringAsync(new Uri(path, UriKind.Relative), Ct);
            if (html.Contains(text, StringComparison.Ordinal))
                return html;
            await Task.Delay(50, Ct);
        } while (DateTime.UtcNow < deadline);
        Assert.Contains(text, html, StringComparison.Ordinal);
        return html;
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryField();
}
