using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Kenny.Core.Ai;
using Kenny.Core.Jobs;
using Kenny.Web.Components;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class InboxTests
{
    static readonly Dictionary<string, string?> Settings = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };

    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task Global_navigation_counts_only_actionable_work_and_keeps_account_actions_in_menu()
    {
        await using var app = new KennyWebFactory(Settings);
        using var client = app.CreateClient();
        var parser = new HtmlParser();

        var emptyHtml = await client.GetStringAsync(new Uri("/inbox", UriKind.Relative), Ct);
        var empty = await parser.ParseDocumentAsync(emptyHtml, Ct);
        var emptyNav = Assert.Single(empty.QuerySelectorAll("nav[aria-label='Kenny']"));
        var emptyInbox = Assert.Single(emptyNav.QuerySelectorAll("a[href='inbox']"));
        Assert.Equal("Inbox", emptyInbox.TextContent.Trim());
        Assert.Empty(emptyInbox.QuerySelectorAll("span"));
        Assert.Equal(5, emptyNav.QuerySelectorAll("a").Length);
        Assert.Single(emptyNav.QuerySelectorAll("a[href='']"));
        Assert.Single(emptyNav.QuerySelectorAll("a[href='research']"));
        Assert.Single(emptyNav.QuerySelectorAll("a[href='trash']"));
        Assert.Single(emptyNav.QuerySelectorAll("a[href='inbox/history']"));
        Assert.Equal("page", emptyInbox.GetAttribute("aria-current"));
        Assert.Empty(emptyNav.QuerySelectorAll("a[href='continue']"));
        Assert.DoesNotContain("Review next document", empty.Body?.TextContent, StringComparison.Ordinal);
        var menu = Assert.Single(empty.QuerySelectorAll("header details"));
        Assert.Single(menu.QuerySelectorAll("summary"));
        Assert.Single(menu.QuerySelectorAll("a[href='account']"));
        Assert.Single(menu.QuerySelectorAll("a[href='settings']"));
        Assert.Single(menu.QuerySelectorAll("a[href='settings#usage']"));
        Assert.Single(menu.QuerySelectorAll("a[href='maintenance']"));
        Assert.Single(menu.QuerySelectorAll("form[method='post'][action='sign-out']"));
        var emptyTabs = await InboxTabsAsync(parser, emptyHtml);
        Assert.All(emptyTabs.QuerySelectorAll("a"), tab => Assert.Empty(tab.QuerySelectorAll("span")));
        Assert.Contains("All caught up!", emptyHtml, StringComparison.Ordinal);
        Assert.Contains("img/kenny-sleep", emptyHtml, StringComparison.Ordinal);

        await AddAsync(app, JobState.Review);
        await AddAsync(app, JobState.Failed);
        await AddAsync(app, JobState.Processing);

        var populatedHtml = await client.GetStringAsync(new Uri("/inbox", UriKind.Relative), Ct);
        var populated = await parser.ParseDocumentAsync(populatedHtml, Ct);
        var nav = Assert.Single(populated.QuerySelectorAll("nav[aria-label='Kenny']"));
        var inbox = Assert.Single(nav.QuerySelectorAll("a[href='inbox']"));
        Assert.Equal("2", Assert.Single(inbox.QuerySelectorAll("span")).TextContent);
        var tabs = await InboxTabsAsync(parser, populatedHtml);
        Assert.Equal("3", Assert.Single(Assert.Single(tabs.QuerySelectorAll("a[href='inbox']")).QuerySelectorAll("span")).TextContent);
        Assert.Equal("1", Assert.Single(Assert.Single(tabs.QuerySelectorAll("a[href='inbox/ready']")).QuerySelectorAll("span")).TextContent);
        Assert.Equal("1", Assert.Single(Assert.Single(tabs.QuerySelectorAll("a[href='inbox/processing']")).QuerySelectorAll("span")).TextContent);
        Assert.Equal("1", Assert.Single(Assert.Single(tabs.QuerySelectorAll("a[href='inbox/attention']")).QuerySelectorAll("span")).TextContent);
        Assert.DoesNotContain("@Count", nav.TextContent, StringComparison.Ordinal);
        Assert.Contains("href=\"continue\" class=\"btn btn-primary no-underline hover:no-underline\">Review next document</a>",
            populatedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inbox_tabs_separate_unfinished_work_and_keep_legacy_links_working()
    {
        await using var app = new KennyWebFactory(Settings);
        var ready = await AddAsync(app, JobState.Review);
        var failed = await AddAsync(app, JobState.Failed);
        var processing = await AddAsync(app, JobState.Processing);
        var scanning = await AddAsync(app, JobState.Scanning);
        var done = await AddAsync(app, JobState.Done);
        using var client = app.CreateClient();

        var all = await client.GetStringAsync(new Uri("/inbox", UriKind.Relative), Ct);
        var readyView = await client.GetStringAsync(new Uri("/inbox/ready", UriKind.Relative), Ct);
        var attention = await client.GetStringAsync(new Uri("/inbox/attention", UriKind.Relative), Ct);
        var processingView = await client.GetStringAsync(new Uri("/inbox/processing", UriKind.Relative), Ct);
        var needsYou = await client.GetStringAsync(new Uri("/inbox/needs-you", UriKind.Relative), Ct);
        var working = await client.GetStringAsync(new Uri("/inbox/working", UriKind.Relative), Ct);
        var history = await client.GetStringAsync(new Uri("/inbox/history", UriKind.Relative), Ct);

        Assert.Contains($"jobs/{ready.Id}", all, StringComparison.Ordinal);
        Assert.Contains($"jobs/{failed.Id}", all, StringComparison.Ordinal);
        Assert.Contains($"jobs/{processing.Id}", all, StringComparison.Ordinal);
        Assert.Contains($"jobs/{scanning.Id}", all, StringComparison.Ordinal);
        Assert.DoesNotContain($"jobs/{done.Id}", all, StringComparison.Ordinal);
        Assert.Contains($"jobs/{ready.Id}", readyView, StringComparison.Ordinal);
        Assert.DoesNotContain($"jobs/{failed.Id}", readyView, StringComparison.Ordinal);
        Assert.Contains($"jobs/{failed.Id}", attention, StringComparison.Ordinal);
        Assert.DoesNotContain($"jobs/{processing.Id}", attention, StringComparison.Ordinal);
        Assert.Contains($"jobs/{processing.Id}", processingView, StringComparison.Ordinal);
        Assert.Contains($"jobs/{scanning.Id}", processingView, StringComparison.Ordinal);
        Assert.Contains("Scanning", processingView, StringComparison.Ordinal);
        Assert.Contains($"jobs/{ready.Id}", needsYou, StringComparison.Ordinal);
        Assert.Contains($"jobs/{failed.Id}", needsYou, StringComparison.Ordinal);
        Assert.DoesNotContain($"jobs/{processing.Id}", needsYou, StringComparison.Ordinal);
        Assert.Contains($"jobs/{processing.Id}", working, StringComparison.Ordinal);
        Assert.Contains($"jobs/{done.Id}", history, StringComparison.Ordinal);
        Assert.DoesNotContain($"jobs/{ready.Id}", history, StringComparison.Ordinal);
        var historyDocument = await new HtmlParser().ParseDocumentAsync(history, Ct);
        var historyNav = Assert.Single(historyDocument.QuerySelectorAll("nav[aria-label='Kenny']"));
        Assert.Equal("page", Assert.Single(historyNav.QuerySelectorAll("a[href='inbox/history']")).GetAttribute("aria-current"));
        Assert.Null(Assert.Single(historyNav.QuerySelectorAll("a[href='inbox']")).GetAttribute("aria-current"));
        var unknown = await client.GetStringAsync(new Uri("/inbox/unknown", UriKind.Relative), Ct);
        Assert.Contains("This inbox view does not exist", unknown, StringComparison.Ordinal);
        Assert.DoesNotContain($"jobs/{done.Id}", unknown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Continue_resumes_the_oldest_ready_job_without_a_browser_returning_to_the_list()
    {
        await using var app = new KennyWebFactory(Settings);
        var now = DateTimeOffset.UtcNow;
        var first = await AddAsync(app, JobState.Review, now.AddMinutes(-2));
        await AddAsync(app, JobState.Review, now);
        await AddAsync(app, JobState.Processing, now.AddMinutes(-5));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri("/continue", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/jobs/{first.Id}", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Continue_returns_to_needs_you_when_no_review_job_is_ready()
    {
        await using var app = new KennyWebFactory(Settings);
        await AddAsync(app, JobState.Processing);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri("/continue", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/inbox/needs-you", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Home_activity_updates_when_jobs_change_and_keeps_mixed_states_visible()
    {
        await using var app = new KennyWebFactory(Settings);
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(app.Services.GetRequiredService<JobInbox>());
        context.Services.AddSingleton(app.Services.GetRequiredService<JobEvents>());
        var activity = context.Render<HomeActivity>();
        var badge = context.Render<InboxBadge>();
        activity.WaitForAssertion(() => Assert.DoesNotContain("Inbox activity", activity.Markup, StringComparison.Ordinal));
        badge.WaitForAssertion(() => Assert.DoesNotContain("<span", badge.Markup, StringComparison.Ordinal));

        await AddAsync(app, JobState.Review);
        await AddAsync(app, JobState.Processing);
        await AddAsync(app, JobState.Scanning);
        var failed = await AddAsync(app, JobState.Failed);
        await app.Services.GetRequiredService<JobStore>().UpdateAsync(failed.Id, j => j.AnalysisProblem = AnalysisProblem.DailyLimit, Ct);

        activity.WaitForAssertion(() =>
        {
            Assert.Contains("1 ready for review", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("1 processing", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("1 scanning", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("1 needs attention", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("AI processing was limited", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("href=\"continue\"", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("inbox/attention", activity.Markup, StringComparison.Ordinal);
            Assert.Contains("settings#usage", activity.Markup, StringComparison.Ordinal);
        });
        badge.WaitForAssertion(() => Assert.Contains(">2</span>", badge.Markup, StringComparison.Ordinal));

        await app.Services.GetRequiredService<JobStore>().UpdateAsync(failed.Id, j => j.State = JobState.Processing, Ct);
        badge.WaitForAssertion(() => Assert.Contains(">1</span>", badge.Markup, StringComparison.Ordinal));
        activity.WaitForAssertion(() =>
        {
            Assert.Contains("2 processing", activity.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("needs attention", activity.Markup, StringComparison.Ordinal);
        });
    }

    static Task<Job> AddAsync(KennyWebFactory app, JobState state, DateTimeOffset? created = null)
    {
        var time = created ?? DateTimeOffset.UtcNow;
        return app.Services.GetRequiredService<JobStore>().AddAsync(new Job
        {
            Id = JobFolders.NewId(),
            User = "tester",
            Scanner = "Synthetic scanner",
            Preset = "page-by-page",
            State = state,
            Created = time,
            Updated = time,
            Reviewed = state == JobState.Done ? time : null,
        }, Ct);
    }

    static async Task<IElement> InboxTabsAsync(HtmlParser parser, string html)
    {
        var start = html.IndexOf("<nav aria-label=\"Inbox views\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var document = await parser.ParseDocumentAsync(html[start..], Ct);
        return Assert.Single(document.QuerySelectorAll("nav[aria-label='Inbox views']"));
    }
}
