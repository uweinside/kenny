using Bunit;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Rules;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Kenny.Web.Access;
using Kenny.Web.Components.Pages.Settings;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class TagSettingsTests
{
    static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_page_saves_a_tag_with_a_subject_and_lists_it_with_its_mode()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var store = app.Services.GetRequiredService<TagStore>();
        await store.ImportContextRulesAsync(Ct);
        using var context = Context(store, app.Services.GetRequiredService<TagTrialService>());
        var page = context.Render<TagsSettingsPage>();
        page.WaitForAssertion(() => Assert.Contains("Versicherung", page.Find("ul.divide-y").TextContent, StringComparison.Ordinal));

        page.Find("#tag-name").Change("Familie Muster");
        page.Find("#tag-rule").Change("Alles, was Familie Muster betrifft.");
        Button(page, "Add a person or thing").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#tag-subject-name-0")));
        page.Find("#tag-subject-name-0").Change("Erika Muster");
        page.Find("#tag-subject-terms-0").Change("E. Muster\nMusterweg 5");
        page.Find("#tag-reach").Change(TagReach.Mentioned.ToString());
        page.Find("#tag-mode").Change(TagMode.Suggest.ToString());
        await page.Find("form").SubmitAsync();

        var definition = Assert.Single(await store.ListAsync(Ct), tag => tag.Definition.Name == "Familie Muster").Definition;
        Assert.Equal((TagMode.Suggest, TagReach.Mentioned), (definition.Mode, definition.Reach));
        Assert.Equal(["E. Muster", "Musterweg 5"], Assert.Single(definition.Subjects).Terms);
        Assert.Contains("Tag saved.", page.Markup, StringComparison.Ordinal);
        Assert.Contains("Edit Familie Muster", page.Find("#tag-form").TextContent, StringComparison.Ordinal);
        var listed = page.FindAll("ul.divide-y button").Single(b => b.TextContent.Contains("Familie Muster", StringComparison.Ordinal));
        Assert.Contains("Suggest", listed.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Choosing_a_tag_focuses_the_heading_with_its_name_even_when_already_open()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var store = app.Services.GetRequiredService<TagStore>();
        await store.ImportContextRulesAsync(Ct);
        using var context = Context(store, app.Services.GetRequiredService<TagTrialService>());
        var page = context.Render<TagsSettingsPage>();
        const string tagButtons = "[aria-labelledby='tag-list'] li button";
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(tagButtons)));

        await page.FindAll(tagButtons).Single(button =>
            button.TextContent.Contains("Versicherung", StringComparison.Ordinal)).ClickAsync();

        page.WaitForAssertion(() =>
        {
            Assert.Equal("Edit Versicherung", page.Find("#tag-form").TextContent);
            context.JSInterop.VerifyFocusAsyncInvoke();
        });

        await page.Find($"{tagButtons}[aria-current='true']").ClickAsync();

        page.WaitForAssertion(() => context.JSInterop.VerifyFocusAsyncInvoke(2));
    }

    [Fact]
    public async Task Saving_an_edited_tag_does_not_move_focus_to_the_heading()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var store = app.Services.GetRequiredService<TagStore>();
        await store.ImportContextRulesAsync(Ct);
        using var context = Context(store, app.Services.GetRequiredService<TagTrialService>());
        var page = context.Render<TagsSettingsPage>();
        const string tagButtons = "[aria-labelledby='tag-list'] li button";
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(tagButtons)));
        await page.FindAll(tagButtons).Single(button =>
            button.TextContent.Contains("Versicherung", StringComparison.Ordinal)).ClickAsync();
        await page.Find("#tag-name").ChangeAsync("Synthetic Insurance");

        await page.Find("form").SubmitAsync();

        Assert.Equal("Edit Synthetic Insurance", page.Find("#tag-form").TextContent);
        Assert.Contains("Tag saved.", page.Markup, StringComparison.Ordinal);
        context.JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public async Task A_status_tag_cannot_leave_manual_and_an_unused_tag_is_removed_after_confirmation()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var store = app.Services.GetRequiredService<TagStore>();
        await store.ImportContextRulesAsync(Ct);
        using var context = Context(store, app.Services.GetRequiredService<TagTrialService>());
        var page = context.Render<TagsSettingsPage>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("ul.divide-y button")));

        page.Find("#tag-name").Change("Bezahlt");
        page.WaitForAssertion(() =>
        {
            Assert.True(page.Find("#tag-mode").HasAttribute("disabled"));
            Assert.Equal(TagMode.Manual.ToString(), page.Find("#tag-mode").GetAttribute("value"));
        });

        page.FindAll("ul.divide-y button").Single(b => b.TextContent.Contains("Fahrzeug", StringComparison.Ordinal)).Click();
        page.Find("#tag-remove").Click();
        Assert.Contains(await store.ListAsync(Ct), tag => tag.Definition.Name == "Fahrzeug");
        await page.Find("#tag-remove-confirm").ClickAsync(new());

        Assert.DoesNotContain(await store.ListAsync(Ct), tag => tag.Definition.Name == "Fahrzeug");
        Assert.Contains("Tag removed.", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_imports_the_context_rules_and_keeps_what_is_being_typed()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var store = app.Services.GetRequiredService<TagStore>();
        using var context = Context(store, app.Services.GetRequiredService<TagTrialService>());
        var page = context.Render<TagsSettingsPage>();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#tag-import")));
        page.Find("#tag-name").Change("Familie Muster");

        await page.Find("#tag-import").ClickAsync(new());

        page.WaitForAssertion(() => Assert.Contains("tags added", page.Markup, StringComparison.Ordinal));
        Assert.Empty(page.FindAll("#tag-import"));
        Assert.Contains("Versicherung", page.Find("ul.divide-y").TextContent, StringComparison.Ordinal);
        Assert.Equal("Familie Muster", page.Find("#tag-name").GetAttribute("value"));
    }

    [Fact]
    public async Task The_tag_page_shows_visible_outcomes_and_marks_a_demoted_tag()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        var store = app.Services.GetRequiredService<TagStore>();
        await store.ImportContextRulesAsync(Ct);
        var caller = (await app.Services.GetRequiredService<AccountService>()
            .CreateAsync("track-user", "Track User", "synthetic-password-1", false, null, Ct)).Account;
        Assert.NotNull(caller);
        var database = app.Services.GetRequiredService<IDbContextFactory<KennyDb>>();
        await using (var db = await database.CreateDbContextAsync(Ct))
        {
            var tag = db.Set<DocumentTag>().Single(stored => stored.Name == "Versicherung");
            var reviewedAt = TimeProvider.System.GetUtcNow();
            for (var i = 0; i < TagPerformanceService.MinimumPrefillProposals; i++)
            {
                var id = Guid.CreateVersion7().ToString("N");
                db.Jobs.Add(new Job
                {
                    Id = id,
                    User = caller.Username,
                    Scanner = "synthetic",
                    Preset = "synthetic",
                    State = JobState.Done,
                    Created = reviewedAt,
                    Updated = reviewedAt,
                });
                var document = new Document
                {
                    OwnerId = caller.Id,
                    Source = "scan",
                    SourceItemId = id,
                    SourcePart = 1,
                    Title = $"Synthetic review {i}",
                    FiledAt = reviewedAt,
                    ReviewedAt = reviewedAt,
                };
                document.Jobs.Add(new DocumentJob { JobId = id });
                if (i < 3)
                    document.Tags.Add(tag);
                document.ReviewEvidence.Add(new DocumentReviewEvidence
                {
                    Target = TargetKind.Tag,
                    TargetName = tag.Name,
                    Value = tag.Name,
                    Quote = "Synthetic quotation",
                    EvidenceGrade = EvidenceGrade.Verbatim,
                    Grade = ValueGrade.Review,
                });
                db.Documents.Add(document);
            }
            await db.SaveChangesAsync(Ct);
        }

        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(store);
        context.Services.AddSingleton(app.Services.GetRequiredService<TagTrialService>());
        context.AddAuthorization().SetAuthorized(caller.Username);
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        var page = context.Render<TagsSettingsPage>(parameters => parameters.AddCascadingValue(authentication));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("ul.divide-y button")));
        page.FindAll("ul.divide-y button").Single(button =>
            button.TextContent.Contains("Versicherung", StringComparison.Ordinal)).Click();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("Demoted to suggest", page.Markup, StringComparison.Ordinal);
            Assert.Contains("Review record", page.Markup, StringComparison.Ordinal);
            Assert.Contains("Synthetic review 3", page.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Trying_a_rule_previews_the_cost_before_confirming_the_paid_run()
    {
        using var mistral = new MistralMock();
        await using var kenny = new JobHarness(null, options =>
        {
            options.Mistral.Url = mistral.Url;
            options.Context.File = JobHarness.ParityContext;
        });
        await kenny.PrepareAsync();
        await kenny.GetRequired<Kenny.Core.Settings.ArchiveContextStore>().InitializeAsync(Ct);
        var caller = await kenny.TestUserAsync();
        await using (var seedDb = kenny.Database())
        {
            var document = new Document
            {
                OwnerId = caller.Id,
                Source = "test",
                SourceItemId = "trial-ui",
                SourcePart = 1,
                Title = "Synthetic trial document",
                FiledAt = DateTimeOffset.UtcNow,
                ReviewedAt = DateTimeOffset.UtcNow,
            };
            var page = new DocumentPage { Number = 1, SourceNumber = 1 };
            page.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Mistral, Text = "Erika Muster received invoice 4711." });
            document.Pages.Add(page);
            seedDb.Documents.Add(document);
            await seedDb.SaveChangesAsync(Ct);
        }
        using var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(kenny.GetRequired<TagStore>());
        context.Services.AddSingleton(kenny.GetRequired<TagTrialService>());
        context.AddAuthorization().SetAuthorized(caller.Username);
        var authentication = Task.FromResult(new AuthenticationState(KennyClaims.Principal(caller)));
        var component = context.Render<TagsSettingsPage>(parameters => parameters.AddCascadingValue(authentication));
        component.WaitForAssertion(() => Assert.NotEmpty(component.FindAll("#tag-try-rule")));
        component.Find("#tag-name").Change("Family trial");
        component.Find("#tag-rule").Change("Documents that directly concern Erika Muster.");
        await component.Find("#tag-try-rule").ClickAsync();

        Assert.Empty(mistral.ChatRequests);
        Assert.Contains("Try this definition?", component.Markup, StringComparison.Ordinal);
        Assert.Contains("Estimated cost:", component.Markup, StringComparison.Ordinal);
        mistral.Chat((200, MistralMock.ChatAnswer(System.Text.Json.JsonSerializer.Serialize(new
        {
            tags = new[]
            {
                new { name = "Family trial", tag = "Family trial", urteil = "ja", grund = "Erika is the recipient.", beleg = "Erika Muster" },
            },
        }))));
        await component.FindAll("button").Single(button => button.TextContent.Trim() == "Run paid trial").ClickAsync();

        component.WaitForAssertion(() => Assert.Contains("Would gain the tag", component.Markup, StringComparison.Ordinal));
        Assert.Single(mistral.ChatRequests);
        await using var db = kenny.Database();
        Assert.Empty((await db.Documents.Include(document => document.Tags).SingleAsync(Ct)).Tags);
    }

    static BunitContext Context(TagStore store, TagTrialService trials)
    {
        var context = new BunitContext();
        context.Services.AddKennyLocalization();
        context.Services.AddSingleton(store);
        context.Services.AddSingleton(trials);
        context.AddAuthorization().SetAuthorized("tester");
        return context;
    }

    static AngleSharp.Dom.IElement Button(IRenderedComponent<TagsSettingsPage> page, string text) =>
        page.FindAll("button").Single(b => b.TextContent.Trim() == text);
}
